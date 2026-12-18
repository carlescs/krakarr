import { Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { combineLatest, debounceTime, merge } from 'rxjs';
import { Api, errorMessage } from '../../core/api';
import { Auth } from '../../core/auth';
import { Events } from '../../core/events';
import { BytesPipe } from '../../core/format';
import { TranscodeJobPosition, TranscodeStatus } from '../../core/models';
import { Toasts } from '../../core/toast';
import { transcodeState } from '../../core/transcoding';
import { TranscodeJobs } from './transcode-jobs/transcode-jobs';
import { TranscodeStats } from './transcode-stats/transcode-stats';

export type TranscodingTab = 'queue' | 'history' | 'stats';

/** Tabs this page used to have, now sections of the settings: old links and bookmarks go there. */
const MOVED_TO_SETTINGS: Record<string, string> = { rules: 'reencoding-rules', encoders: 'encoders', settings: 'reencoding' };

/** The page's tab for each of the server's job lists. */
const TAB_OF: Record<TranscodeJobPosition['status'], TranscodingTab> = { active: 'queue', history: 'history' };

/**
 * Re-encoding: the queue and history of jobs and statistics. Each tab has its own URL, /transcoding/<tab>, so notifications can
 * link to one; `?job=<id>` (the tasks menu's links) also scrolls to that job and highlights it, opening the tab it is in. The rules, the encoders and the options are admin settings (Settings → Re-encoding).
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
  /** The job to scroll to and highlight (`?job=`), once its place in the open tab's list is known. */
  protected readonly focus = signal<{ id: number; index: number } | null>(null);

  /** One line on what the worker is doing, or why it isn't. */
  protected readonly state = computed(() => {
    const s = this.status();
    return s ? transcodeState(s) : null;
  });

  ngOnInit() {
    combineLatest([this.route.paramMap, this.route.queryParamMap]).pipe(takeUntilDestroyed(this.destroyRef)).subscribe(([params, query]) => {
      const wanted = params.get('tab');
      const moved = wanted ? MOVED_TO_SETTINGS[wanted] : undefined;
      if (moved && this.auth.isAdmin()) {
        void this.router.navigate(['/settings', moved], { replaceUrl: true });
        return;
      }
      this.tab.set(this.tabs.some(t => t.id === wanted) ? wanted as TranscodingTab : 'queue');
      const job = Number(query.get('job'));
      void this.locate(Number.isInteger(job) && job > 0 ? job : null);
    });
    merge(this.events.transcodeQueueUpdated, this.events.resynced).pipe(debounceTime(300), takeUntilDestroyed(this.destroyRef))
      .subscribe(() => void this.loadStatus());
    void this.loadStatus();
  }

  private locating = 0;

  /**
   * Finds where the linked job is listed: in the open tab, it is scrolled to and highlighted; in the other list (it started
   * or finished since the link was made, or the link names no tab) that tab opens instead, keeping the link.
   */
  private async locate(id: number | null) {
    const attempt = ++this.locating;
    this.focus.set(null);
    if (id == null) return;
    let position: TranscodeJobPosition;
    try {
      position = await this.api.transcodeJobPosition(id);
    } catch {
      if (attempt === this.locating) this.toasts.show('That job is no longer in the queue or the history.', 'info');
      return;
    }
    if (attempt !== this.locating) return;
    const tab = TAB_OF[position.status];
    if (tab !== this.tab()) {
      void this.router.navigate(['/transcoding', tab], { queryParams: { job: id }, replaceUrl: true });
      return;
    }
    this.focus.set({ id, index: position.index });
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
