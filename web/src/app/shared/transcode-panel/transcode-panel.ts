import { Component, DestroyRef, OnInit, computed, inject, input, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { debounceTime } from 'rxjs';
import { Api, errorMessage } from '../../core/api';
import { Events } from '../../core/events';
import { BytesPipe } from '../../core/format';
import { TranscodeJob, TranscodeScanResult, TranscodeScope } from '../../core/models';
import { Toasts } from '../../core/toast';

/**
 * Re-encoding for one movie or series (staff): whether the rules would pick its files, queuing them by hand (a whole
 * series or one season), the jobs waiting or running for it, and "never re-encode".
 */
@Component({
  selector: 'kr-transcode-panel',
  imports: [FormsModule, RouterLink, BytesPipe],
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
  protected readonly preview = signal<TranscodeScanResult | null>(null);
  protected readonly busy = signal(false);
  /** null = the whole series. */
  protected season: number | null = null;
  /** Ignore the rules' conditions: any file not already in a rule's target codec is picked. */
  protected force = false;
  private readonly ref = computed(() => (this.movieId() != null ? { movieId: this.movieId() } : { seriesId: this.seriesId() }));

  ngOnInit() {
    this.api.transcodeExclusion(this.ref()).then(x => this.excluded.set(x.excluded)).catch(() => { /* toggle stays hidden */ });
    this.events.transcodeQueueUpdated.pipe(debounceTime(300), takeUntilDestroyed(this.destroyRef)).subscribe(() => void this.loadJobs());
    void this.loadJobs();
  }

  private scope(): TranscodeScope {
    return {
      ...this.ref(),
      ...(this.season != null && this.seriesId() != null ? { seasonNumber: this.season } : {}),
      ...(this.force ? { force: true } : {}),
    };
  }

  private async loadJobs() {
    try {
      const page = await this.api.transcodeJobs({ status: 'active', page: 1, pageSize: 20, ...this.ref() });
      this.jobs.set(page.items);
    } catch { /* the list just stays as it was */ }
  }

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
      const result = await this.api.queueTranscode(this.scope());
      this.preview.set(result);
      this.toasts.show(result.queued > 0 ? `${result.queued} file(s) queued for re-encoding`
        : result.reason ?? 'No file matches a re-encoding rule');
      await this.loadJobs();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.busy.set(false);
    }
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
