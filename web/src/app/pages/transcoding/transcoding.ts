import { Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { debounceTime, merge } from 'rxjs';
import { Api, errorMessage } from '../../core/api';
import { Auth } from '../../core/auth';
import { Events } from '../../core/events';
import { BytesPipe } from '../../core/format';
import { TranscodeStatus } from '../../core/models';
import { Toasts } from '../../core/toast';
import { TranscodeEncoders } from './transcode-encoders/transcode-encoders';
import { TranscodeJobs } from './transcode-jobs/transcode-jobs';
import { TranscodeRules } from './transcode-rules/transcode-rules';
import { TranscodeSettingsForm } from './transcode-settings/transcode-settings';
import { TranscodeStats } from './transcode-stats/transcode-stats';

export type TranscodingTab = 'queue' | 'history' | 'stats' | 'rules' | 'encoders' | 'settings';

/**
 * Re-encoding: the queue and history of jobs, statistics, the rules that pick files, which encoders work on this host and (admins)
 * the settings. Each tab has its own URL, /transcoding/<tab>, so the health check and notifications can link to one.
 */
@Component({
  selector: 'kr-transcoding',
  imports: [RouterLink, BytesPipe, TranscodeJobs, TranscodeRules, TranscodeEncoders, TranscodeSettingsForm, TranscodeStats],
  templateUrl: './transcoding.html',
  styleUrl: './transcoding.scss',
})
export class TranscodingPage implements OnInit {
  private readonly api = inject(Api);
  private readonly auth = inject(Auth);
  private readonly events = inject(Events);
  private readonly toasts = inject(Toasts);
  private readonly route = inject(ActivatedRoute);
  private readonly destroyRef = inject(DestroyRef);

  protected readonly tabs = computed(() => {
    const tabs: { id: TranscodingTab; label: string }[] = [
      { id: 'queue', label: 'Queue' }, { id: 'history', label: 'History' }, { id: 'stats', label: 'Stats' },
      { id: 'rules', label: 'Rules' }, { id: 'encoders', label: 'Encoders' },
    ];
    if (this.auth.isAdmin()) tabs.push({ id: 'settings', label: 'Settings' });
    return tabs;
  });
  protected readonly canConfigure = computed(() => this.tabs().some(t => t.id === 'settings'));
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
      this.tab.set(this.tabs().some(t => t.id === wanted) ? wanted as TranscodingTab : 'queue');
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
