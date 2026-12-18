import { Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { RouterLink } from '@angular/router';
import { debounceTime, merge } from 'rxjs';
import { Api } from '../../../core/api';
import { Events } from '../../../core/events';
import { BytesPipe, DurationPipe } from '../../../core/format';
import { TranscodeJob, TranscodeProgress, TranscodeStatus } from '../../../core/models';
import { transcodeState } from '../../../core/transcoding';

/** How many jobs of the queue are listed (running ones first); the rest are on the Re-encoding page. */
export const TOP_TRANSCODES = 5;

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

  protected readonly status = signal<TranscodeStatus | null>(null);
  /** The first jobs of the queue, running ones first. */
  protected readonly jobs = signal<TranscodeJob[]>([]);
  /** Live progress of running jobs, by job id; cleared on every reload (the jobs carry it then). */
  private readonly live = signal<ReadonlyMap<number, TranscodeProgress>>(new Map());

  protected readonly state = computed(() => {
    const s = this.status();
    return s ? transcodeState(s) : null;
  });
  protected readonly queueSize = computed(() => (this.status()?.stats.queued ?? 0) + (this.status()?.stats.running ?? 0));
  /** Nothing worth a panel: re-encoding is off and nothing was ever queued. */
  protected readonly hidden = computed(() => {
    const s = this.status();
    if (!s) return true;
    const t = s.stats;
    return !s.enabled && t.encoded + t.failed + t.skipped + t.queued + t.running === 0;
  });

  ngOnInit() {
    void this.load();
    // Jobs start and finish in bursts (a scan queues many), so reload at most once a second.
    merge(this.events.transcodeQueueUpdated, this.events.resynced).pipe(debounceTime(1000), takeUntilDestroyed(this.destroyRef))
      .subscribe(() => void this.load());
    this.events.transcodeProgress.pipe(takeUntilDestroyed(this.destroyRef)).subscribe(p => {
      if (this.jobs().some(j => j.id === p.jobId)) this.live.update(live => new Map(live).set(p.jobId, p));
    });
  }

  private async load() {
    try {
      const [status, page] = await Promise.all([
        this.api.transcodeStatus(),
        this.api.transcodeJobs({ status: 'active', page: 1, pageSize: TOP_TRANSCODES }),
      ]);
      this.status.set(status);
      this.jobs.set(page.items);
      this.live.set(new Map());
    } catch {
      // Keep the last known state; the rest of the dashboard matters more than an error here.
    }
  }

  protected progress(job: TranscodeJob): TranscodeProgress | null {
    return this.live().get(job.id) ?? job.progress ?? null;
  }
}
