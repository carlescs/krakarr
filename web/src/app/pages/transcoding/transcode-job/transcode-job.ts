import { DatePipe, DecimalPipe, PercentPipe } from '@angular/common';
import { Component, DestroyRef, OnInit, computed, effect, inject, input, numberAttribute, signal, untracked } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { HttpErrorResponse } from '@angular/common/http';
import { Router, RouterLink } from '@angular/router';
import { debounceTime, filter, merge } from 'rxjs';
import { Api, errorMessage } from '../../../core/api';
import { Dialogs } from '../../../core/dialogs';
import { Events } from '../../../core/events';
import { BytesPipe, DurationPipe } from '../../../core/format';
import { TranscodeJobDetail, TranscodeJobStatus, TranscodeProgress, TranscodeTotals } from '../../../core/models';
import { Toasts } from '../../../core/toast';
import { TRIGGER_LABELS, totalsView } from '../transcode-stats/transcode-stats';
import { describeTranscodeAction } from '../../../core/transcoding';

const STATUS_CLASS: Record<TranscodeJobStatus, string> = {
  Queued: 'bg-slate-500/15 text-slate-300',
  Running: 'bg-accent-500/15 text-accent-300',
  Succeeded: 'bg-emerald-500/15 text-emerald-300',
  Failed: 'bg-rose-500/15 text-rose-300',
  Skipped: 'bg-amber-500/15 text-amber-300',
  Cancelled: 'bg-slate-500/15 text-slate-400',
};

/** One bar of a comparison chart: this job (highlighted) or a group of stored re-encodes it is set against. */
export interface ComparisonRow {
  id: 'job' | 'encoder' | 'codecs' | 'all';
  label: string;
  /** The value, or null when unknown (no bar). */
  value: number | null;
  /** Width in percent of the chart's largest value. */
  width: number;
  /** Re-encodes the group sums (none for the job itself). */
  count: number | null;
}

/** Average bitrate in bits per second of a file of `bytes` that plays for `seconds`, or null when either is unknown. */
export function bitrate(bytes: number | null | undefined, seconds: number | null | undefined): number | null {
  return bytes != null && bytes > 0 && seconds != null && seconds > 0 ? (bytes * 8) / seconds : null;
}

/** Bars scaled to the largest value; rows without a value keep their place with no bar. */
function scale(rows: Omit<ComparisonRow, 'width'>[]): ComparisonRow[] {
  const max = Math.max(0, ...rows.map(r => r.value ?? 0));
  return rows.map(r => ({ ...r, width: max > 0 && r.value != null && r.value > 0 ? (r.value / max) * 100 : 0 }));
}

/**
 * One re-encoding job: what it did (sizes, codecs, encoder, times, its message) with charts of its sizes, of where its
 * time went (waiting, then encoding) and of how its saving and speed compare with the stored statistics of other
 * re-encodes (same encoder, same codecs, all). A running job shows its live progress; the page reloads when the queue
 * changes, and says so when the job is gone.
 */
@Component({
  selector: 'kr-transcode-job',
  imports: [RouterLink, DatePipe, DecimalPipe, PercentPipe, BytesPipe, DurationPipe],
  templateUrl: './transcode-job.html',
  styleUrl: './transcode-job.scss',
})
export class TranscodeJobPage implements OnInit {
  private readonly api = inject(Api);
  private readonly events = inject(Events);
  private readonly toasts = inject(Toasts);
  private readonly dialogs = inject(Dialogs);
  private readonly router = inject(Router);
  private readonly destroyRef = inject(DestroyRef);

  readonly id = input.required({ transform: numberAttribute });

  protected readonly triggerLabels = TRIGGER_LABELS;
  protected readonly describe = describeTranscodeAction;
  protected readonly detail = signal<TranscodeJobDetail | null>(null);
  protected readonly missing = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly busy = signal(false);
  private readonly live = signal<TranscodeProgress | null>(null);
  /** The chart mark under the pointer or focus, e.g. `size:output` or `saved:encoder`. */
  protected readonly hovered = signal<string | null>(null);

  protected readonly job = computed(() => this.detail()?.job ?? null);
  protected readonly active = computed(() => { const s = this.job()?.status; return s === 'Queued' || s === 'Running'; });
  protected readonly progress = computed(() => this.live() ?? this.job()?.progress ?? null);

  protected readonly link = computed(() => {
    const j = this.job();
    return j?.movieId != null ? ['/movies', j.movieId] : j?.seriesId != null ? ['/series', j.seriesId] : null;
  });

  /** Space saved, share saved, speed (× realtime), bitrates and the time waited in the queue. */
  protected readonly figures = computed(() => {
    const d = this.detail();
    if (!d) return null;
    const j = d.job;
    const saved = j.outputSize != null ? j.sourceSize - j.outputSize : null;
    const time = (s: string | null) => (s ? new Date(s).getTime() : null);
    const queued = time(j.queued), started = time(j.started), finished = time(j.finished);
    return {
      saved,
      savedShare: saved != null && j.sourceSize > 0 ? saved / j.sourceSize : null,
      speed: d.durationSeconds && j.encodeSeconds ? d.durationSeconds / j.encodeSeconds : null,
      sourceBitrate: bitrate(j.sourceSize, d.durationSeconds),
      outputBitrate: bitrate(j.outputSize, d.durationSeconds),
      waitSeconds: queued != null && started != null ? Math.max(0, (started - queued) / 1000) : null,
      // Wall-clock time from start to end; a paused encode takes longer than its encode time.
      runSeconds: started != null && finished != null ? Math.max(0, (finished - started) / 1000) : null,
    };
  });

  /** The two size bars, scaled to the original (the larger, unless the file grew). */
  protected readonly sizeChart = computed(() => {
    const j = this.job();
    if (!j || j.outputSize == null || j.sourceSize <= 0) return null;
    const max = Math.max(j.sourceSize, j.outputSize);
    return { source: (j.sourceSize / max) * 100, output: (j.outputSize / max) * 100, grew: j.outputSize > j.sourceSize };
  });

  /** Where the job's time went: waiting in the queue, then running (shares of the whole, for one stacked bar). */
  protected readonly timeChart = computed(() => {
    const f = this.figures();
    if (!f || f.waitSeconds == null || f.runSeconds == null) return null;
    const total = f.waitSeconds + f.runSeconds;
    if (total <= 0) return null;
    return { wait: (f.waitSeconds / total) * 100, run: (f.runSeconds / total) * 100, total };
  });

  /** Share saved, this job against the stored re-encodes like it. */
  protected readonly savedChart = computed(() => {
    const d = this.detail(), f = this.figures();
    if (!d || f?.savedShare == null) return null;
    return scale(this.comparisonRows(d, f.savedShare, t => totalsView(t).savedShare, t => t.encoded));
  });

  /** Encode speed (× realtime), this job against the stored re-encodes like it. */
  protected readonly speedChart = computed(() => {
    const d = this.detail(), f = this.figures();
    if (!d || f?.speed == null) return null;
    return scale(this.comparisonRows(d, f.speed, t => totalsView(t).speed, t => t.encoded + t.skipped));
  });

  /** Where the timeline's tooltip sits: over the middle of the hovered segment, kept off the card's edges. */
  protected tooltipLeft(c: { wait: number; run: number }) {
    const middle = this.hovered() === 'time:wait' ? c.wait / 2 : c.wait + c.run / 2;
    return Math.min(70, Math.max(30, middle));
  }

  constructor() {
    // A different job (a link from this page's own context) loads afresh.
    effect(() => {
      this.id();
      untracked(() => { this.detail.set(null); this.missing.set(false); this.live.set(null); void this.load(); });
    });
  }

  ngOnInit() {
    merge(this.events.transcodeQueueUpdated, this.events.resynced).pipe(debounceTime(500), takeUntilDestroyed(this.destroyRef))
      .subscribe(() => void this.load());
    this.events.transcodeProgress.pipe(filter(p => p.jobId === this.id()), takeUntilDestroyed(this.destroyRef))
      .subscribe(p => this.live.set(p));
  }

  protected async load() {
    const id = this.id();
    try {
      const detail = await this.api.transcodeJob(id);
      if (id !== this.id()) return;
      this.detail.set(detail);
      this.live.set(null);
      this.error.set(null);
    } catch (e) {
      if (id !== this.id()) return;
      if (e instanceof HttpErrorResponse && e.status === 404) {
        this.missing.set(true);
        this.detail.set(null);
      } else {
        this.error.set(errorMessage(e));
      }
    }
  }

  protected statusClass(status: TranscodeJobStatus) { return STATUS_CLASS[status]; }
  protected statusLabel(status: TranscodeJobStatus) { return status === 'Succeeded' ? 'Done' : status === 'Skipped' ? 'Not worth it' : status; }

  protected async retry() {
    const j = this.job();
    if (!j) return;
    await this.run(() => this.api.retryTranscodeJob(j.id), `${j.title} queued again`);
    await this.load();
  }

  /** Stops or cancels an active job (staying here), or removes a finished one and goes back to the history. */
  protected async remove() {
    const j = this.job();
    if (!j) return;
    if (j.status === 'Running' && !(await this.dialogs.confirm(`Stop re-encoding ${j.title}? The original file stays as it is.`, { okLabel: 'Stop', danger: true }))) return;
    if (!this.active() && !(await this.dialogs.confirm(`Remove this job of ${j.title} from the history?`, { okLabel: 'Remove', danger: true }))) return;
    const removed = !this.active();
    if (await this.run(() => this.api.deleteTranscodeJob(j.id), removed ? 'Removed from the history' : null)) {
      if (removed) void this.router.navigate(['/transcoding', 'history']);
      else await this.load();
    }
  }

  private async run(action: () => Promise<unknown>, done: string | null) {
    this.busy.set(true);
    try {
      await action();
      if (done) this.toasts.show(done);
      return true;
    } catch (e) {
      this.toasts.error(errorMessage(e));
      return false;
    } finally {
      this.busy.set(false);
    }
  }

  private comparisonRows(d: TranscodeJobDetail, own: number, value: (t: TranscodeTotals) => number | null, count: (t: TranscodeTotals) => number) {
    const j = d.job;
    const group = (id: ComparisonRow['id'], label: string, t: TranscodeTotals | null) =>
      t ? [{ id, label, value: value(t), count: count(t) }] : [];
    return [
      { id: 'job' as const, label: 'This job', value: own, count: null },
      ...group('encoder', j.encoder ?? 'Same encoder', d.comparison.encoder),
      ...group('codecs', `${j.sourceCodec ?? '?'} → ${j.targetCodec ?? '?'}`, d.comparison.codecs),
      ...group('all', 'All re-encodes', d.comparison.all),
    ];
  }
}
