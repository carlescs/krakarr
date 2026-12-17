import { Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { debounceTime, merge } from 'rxjs';
import { Api, errorMessage } from '../../core/api';
import { Auth } from '../../core/auth';
import { Events } from '../../core/events';
import { BytesPipe } from '../../core/format';
import { TranscodeStatus } from '../../core/models';
import { Toasts } from '../../core/toast';
import { TranscodeJobs } from './transcode-jobs/transcode-jobs';
import { TranscodeStats } from './transcode-stats/transcode-stats';

export type TranscodingTab = 'queue' | 'history' | 'stats';

/** Tabs this page used to have, now sections of the settings: old links and bookmarks go there. */
const MOVED_TO_SETTINGS: Record<string, string> = { rules: 'reencoding-rules', encoders: 'encoders', settings: 'reencoding' };

/**
 * Re-encoding: the queue and history of jobs and statistics. Each tab has its own URL, /transcoding/<tab>, so notifications can
 * link to one. The rules, the encoders and the options are admin settings (Settings → Re-encoding).
 */
@Component({
  selector: 'kr-transcoding',
  imports: [RouterLink, BytesPipe, TranscodeJobs, TranscodeStats],
  templateUrl: './transcoding.html',
  styleUrl: './transcoding.scss',
})
export class TranscodingPage implements OnInit {
  private readonly api = inject(Api);
  private readonly auth = inject(Auth);
  private readonly events = inject(Events);
  private readonly toasts = inject(Toasts);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly destroyRef = inject(DestroyRef);

  protected readonly tabs: { id: TranscodingTab; label: string }[] = [
    { id: 'queue', label: 'Queue' }, { id: 'history', label: 'History' }, { id: 'stats', label: 'Stats' },
  ];
  /** Only admins can change the settings, so only they are pointed there. */
  protected readonly canConfigure = this.auth.isAdmin;
  protected readonly tab = signal<TranscodingTab>('queue');
  protected readonly status = signal<TranscodeStatus | null>(null);
  protected readonly busy = signal(false);

  /** One line on what the worker is doing, or why it isn't. */
  protected readonly state = computed(() => {
    const s = this.status();
    if (!s) return null;
    if (!s.enabled) return { text: 'Disabled', tone: 'text-slate-400' };
    if (s.paused) return { text: 'Paused', tone: 'text-amber-300' };
    if (!s.inWindow) return { text: `Waiting for the window (${s.windowStart}–${s.windowEnd})`, tone: 'text-slate-400' };
    if (s.stats.running > 0) return { text: `Encoding ${s.stats.running} file(s)`, tone: 'text-emerald-300' };
    return { text: s.stats.queued > 0 ? 'Starting…' : 'Idle', tone: 'text-slate-300' };
  });

  ngOnInit() {
    this.route.paramMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe(params => {
      const wanted = params.get('tab');
      const moved = wanted ? MOVED_TO_SETTINGS[wanted] : undefined;
      if (moved && this.auth.isAdmin()) {
        void this.router.navigate(['/settings', moved], { replaceUrl: true });
        return;
      }
      this.tab.set(this.tabs.some(t => t.id === wanted) ? wanted as TranscodingTab : 'queue');
    });
    merge(this.events.transcodeQueueUpdated, this.events.resynced).pipe(debounceTime(300), takeUntilDestroyed(this.destroyRef))
      .subscribe(() => void this.loadStatus());
    void this.loadStatus();
  }

  protected async loadStatus() {
    try {
      this.status.set(await this.api.transcodeStatus());
    } catch (e) { this.toasts.error(errorMessage(e)); }
  }

  protected async togglePause() {
    const s = this.status();
    if (!s) return;
    this.busy.set(true);
    try {
      await (s.paused ? this.api.resumeTranscoding() : this.api.pauseTranscoding());
      await this.loadStatus();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.busy.set(false);
    }
  }

  protected async scan() {
    try {
      await this.api.scanTranscode();
      this.toasts.show('Scanning the library for files to re-encode… The result shows in the tasks menu.');
    } catch (e) { this.toasts.error(errorMessage(e)); }
  }
}
