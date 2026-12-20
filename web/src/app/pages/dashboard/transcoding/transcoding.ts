import {
  Component, DestroyRef, ElementRef, OnInit, afterNextRender, afterRenderEffect, computed, effect, inject, input, output, signal, untracked, viewChild,
} from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { RouterLink } from '@angular/router';
import { debounceTime, merge } from 'rxjs';
import { Api } from '../../../core/api';
import { Events } from '../../../core/events';
import { BytesPipe, DurationPipe } from '../../../core/format';
import { TranscodeJob, TranscodeProgress, TranscodeStatus } from '../../../core/models';
import { transcodeState } from '../../../core/transcoding';

/** Jobs fetched for the panel; only those that fit its current height are shown. */
export const JOB_PAGE_SIZE = 20;
/** Rows shown before the first measurement: figures only, two jobs, or the usual top five. */
const INITIAL_VISIBLE_JOBS: readonly number[] = [0, 2, 5];

/**
 * Dashboard panel on re-encoding: what the worker is doing, the queue with the progress of running jobs, and what it
 * saved so far. Hidden while re-encoding is off and has never run.
 */
@Component({
  selector: 'kr-dashboard-transcoding',
  imports: [RouterLink, BytesPipe, DurationPipe],
  templateUrl: './transcoding.html',
  styleUrl: './transcoding.scss',
  host: { class: 'block' },
})
export class DashboardTranscoding implements OnInit {
  private readonly api = inject(Api);
  private readonly events = inject(Events);
  private readonly destroyRef = inject(DestroyRef);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly jobList = viewChild<ElementRef<HTMLElement>>('jobList');

  /** Height of the panel in grid rows: one shows the figures, taller panels add as many jobs as fit. */
  readonly rows = input(3);
  /** Whether the panel has anything to show; the dashboard leaves no room for it while it hasn't. */
  readonly available = output<boolean>();

  protected readonly status = signal<TranscodeStatus | null>(null);
  /** The first jobs of the queue, running ones first. */
  protected readonly allJobs = signal<TranscodeJob[]>([]);
  private readonly measured = signal<{ rows: number; count: number } | null>(null);
  protected readonly visibleCount = computed(() => {
    const rows = Math.min(Math.max(this.rows(), 1), 3);
    const measured = this.measured();
    const count = measured?.rows === rows ? measured.count : INITIAL_VISIBLE_JOBS[rows - 1];
    return Math.min(this.allJobs().length, count);
  });
  /** Live progress of running jobs, by job id; cleared on every reload (the jobs carry it then). */
  private readonly live = signal<ReadonlyMap<number, TranscodeProgress>>(new Map());

  protected readonly state = computed(() => {
    const s = this.status();
    return s ? transcodeState(s) : null;
  });
  protected readonly queueSize = computed(() => (this.status()?.stats.queued ?? 0) + (this.status()?.stats.running ?? 0));
  protected readonly remainingCount = computed(() => Math.max(0, Math.max(this.queueSize(), this.allJobs().length) - this.visibleCount()));
  /** Nothing worth a panel: re-encoding is off and nothing was ever queued. */
  protected readonly hidden = computed(() => {
    const s = this.status();
    if (!s) return true;
    const t = s.stats;
    return !s.enabled && t.encoded + t.failed + t.skipped + t.queued + t.running === 0;
  });

  constructor() {
    effect(() => {
      const available = !this.hidden();
      untracked(() => this.available.emit(available));
    });
    afterRenderEffect(() => {
      this.allJobs();
      this.measured();
      this.rows();
      this.status();
      this.live();
      untracked(() => this.measure());
    });
    afterNextRender(() => {
      const measure = () => this.measure();
      const observer = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver(measure);
      observer?.observe(this.host.nativeElement);
      window.addEventListener('resize', measure, { passive: true });
      this.destroyRef.onDestroy(() => {
        observer?.disconnect();
        window.removeEventListener('resize', measure);
      });
    });
  }

  ngOnInit() {
    void this.load();
    // Jobs start and finish in bursts (a scan queues many), so reload at most once a second.
    merge(this.events.transcodeQueueUpdated, this.events.resynced).pipe(debounceTime(1000), takeUntilDestroyed(this.destroyRef))
      .subscribe(() => void this.load());
    this.events.transcodeProgress.pipe(takeUntilDestroyed(this.destroyRef)).subscribe(p => {
      if (this.allJobs().some(j => j.id === p.jobId)) this.live.update(live => new Map(live).set(p.jobId, p));
    });
  }

  private async load() {
    try {
      const [status, page] = await Promise.all([
        this.api.transcodeStatus(),
        this.api.transcodeJobs({ status: 'active', page: 1, pageSize: JOB_PAGE_SIZE }),
      ]);
      this.status.set(status);
      this.allJobs.set(page.items);
      this.live.set(new Map());
    } catch {
      // Keep the last known state; the rest of the dashboard matters more than an error here.
    }
  }

  private measure(): void {
    const list = this.jobList()?.nativeElement;
    if (!list || this.rows() <= 1) return;
    const available = list.clientHeight;
    const rows = Array.from(list.children) as HTMLElement[];
    if (available <= 0 || rows.length === 0 || rows[0].offsetHeight <= 0) return;

    let used = 0;
    let count = 0;
    for (const row of rows) {
      const height = row.offsetHeight;
      if (used + height > available) break;
      used += height;
      count++;
    }
    const panelRows = Math.min(Math.max(this.rows(), 1), 3);
    const previous = this.measured();
    if (!previous || previous.rows !== panelRows || previous.count !== count) this.measured.set({ rows: panelRows, count });
  }

  protected progress(job: TranscodeJob): TranscodeProgress | null {
    return this.live().get(job.id) ?? job.progress ?? null;
  }
}
