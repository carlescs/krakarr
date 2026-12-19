import { Component, DestroyRef, OnInit, computed, inject, input, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { debounceTime } from 'rxjs';
import { Api, errorMessage } from '../../core/api';
import { Events } from '../../core/events';
import { AgoPipe, BytesPipe } from '../../core/format';
import { TranscodeJob, TranscodeJobStatus, TranscodeScanResult, TranscodeScope } from '../../core/models';
import { Toasts } from '../../core/toast';
import { CustomTranscodeDialog } from '../custom-transcode/custom-transcode';
import { transcodeStatusClass, transcodeStatusLabel } from '../../core/transcode-status';
import { ForceTranscodeDialog, queuedMessage } from '../force-transcode/force-transcode';

/** How many finished jobs the panel lists. */
const RECENT_JOBS = 3;

/**
 * Re-encoding for one movie or series (staff): whether the rules would pick its files, queuing them by hand (a whole
 * series or one season; when no rule's conditions match, offering to force them; or with options chosen for that run),
 * the jobs waiting or running for it and the last finished ones (each linking to its page), and "never re-encode".
 */
@Component({
  selector: 'kr-transcode-panel',
  imports: [FormsModule, RouterLink, AgoPipe, BytesPipe, ForceTranscodeDialog, CustomTranscodeDialog],
  templateUrl: './transcode-panel.html',
  styleUrl: './transcode-panel.scss',
})
export class TranscodePanel implements OnInit {
  private readonly api = inject(Api);
  private readonly events = inject(Events);
  private readonly toasts = inject(Toasts);
  private readonly destroyRef = inject(DestroyRef);

  readonly movieId = input<number | undefined>();
  readonly seriesId = input<number | undefined>();
  /** Season numbers to offer (series): queue one of them instead of the whole series. */
  readonly seasons = input<number[]>([]);

  protected readonly excluded = signal<boolean | null>(null);
  protected readonly jobs = signal<TranscodeJob[]>([]);
  /** The latest finished jobs (newest first), up to {@link RECENT_JOBS}. */
  protected readonly recent = signal<TranscodeJob[]>([]);
  protected readonly preview = signal<TranscodeScanResult | null>(null);
  protected readonly busy = signal(false);
  /** The rejected re-encode the force dialog asks about, if open. */
  protected readonly forceAsk = signal<{ scope: TranscodeScope; label: string; reason: string | null } | null>(null);
  /** The scope the "re-encode with options" dialog is open for. */
  protected readonly customAsk = signal<{ scope: TranscodeScope; label: string } | null>(null);
  /** null = the whole series. */
  protected season: number | null = null;
  private readonly ref = computed(() => (this.movieId() != null ? { movieId: this.movieId() } : { seriesId: this.seriesId() }));

  ngOnInit() {
    this.api.transcodeExclusion(this.ref()).then(x => this.excluded.set(x.excluded)).catch(() => { /* toggle stays hidden */ });
    this.events.transcodeQueueUpdated.pipe(debounceTime(300), takeUntilDestroyed(this.destroyRef)).subscribe(() => void this.loadJobs());
    void this.loadJobs();
  }

  protected scope(): TranscodeScope {
    return {
      ...this.ref(),
      ...(this.season != null && this.seriesId() != null ? { seasonNumber: this.season } : {}),
    };
  }

  /** What the scope names, for the force dialog. */
  protected label(): string {
    if (this.movieId() != null) return 'this movie';
    if (this.season == null) return 'this series';
    return this.season === 0 ? 'the specials' : `season ${this.season}`;
  }

  private async loadJobs() {
    const [active, history] = await Promise.allSettled([
      this.api.transcodeJobs({ status: 'active', page: 1, pageSize: 20, ...this.ref() }),
      this.api.transcodeJobs({ status: 'history', page: 1, pageSize: RECENT_JOBS, ...this.ref() }),
    ]);
    // A list that fails to load just stays as it was.
    if (active.status === 'fulfilled') this.jobs.set(active.value.items);
    if (history.status === 'fulfilled') this.recent.set(history.value.items);
  }

  protected statusClass(status: TranscodeJobStatus) { return transcodeStatusClass(status); }
  protected statusLabel(status: TranscodeJobStatus) { return transcodeStatusLabel(status); }

  protected async check() {
    this.busy.set(true);
    try {
      this.preview.set(await this.api.previewTranscode(this.scope()));
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.busy.set(false);
    }
  }

  protected async queue() {
    this.busy.set(true);
    try {
      const scope = this.scope();
      const result = await this.api.queueTranscode(scope);
      this.preview.set(result);
      if (result.queued === 0 && result.canForce) this.forceAsk.set({ scope, label: this.label(), reason: result.reason });
      else this.toasts.show(queuedMessage(result));
      await this.loadJobs();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.busy.set(false);
    }
  }

  protected async forced(result: TranscodeScanResult) {
    this.forceAsk.set(null);
    this.preview.set(result);
    this.toasts.show(queuedMessage(result));
    await this.loadJobs();
  }

  protected async setExcluded(excluded: boolean) {
    try {
      await this.api.setTranscodeExclusion(this.ref(), excluded);
      this.excluded.set(excluded);
      if (excluded) await this.loadJobs();
    } catch (e) {
      this.excluded.set(!excluded);
      this.toasts.error(errorMessage(e));
    }
  }
}
