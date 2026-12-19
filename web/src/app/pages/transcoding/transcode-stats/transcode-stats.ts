import { DatePipe, DecimalPipe, PercentPipe } from '@angular/common';
import { Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { debounceTime, merge } from 'rxjs';
import { Api, errorMessage } from '../../../core/api';
import { Auth } from '../../../core/auth';
import { Dialogs } from '../../../core/dialogs';
import { Events } from '../../../core/events';
import { BytesPipe, DurationPipe } from '../../../core/format';
import { TranscodeStatistics, TranscodeTotals, TranscodeTrigger } from '../../../core/models';
import { Toasts } from '../../../core/toast';

/** Derived figures of a set of totals: space saved, share saved and encode speed (× realtime). */
export interface TotalsView {
  saved: number;
  /** Fraction of the originals' size saved, or null without successes. */
  savedShare: number | null;
  /** Video seconds encoded per second of work, or null when unknown. */
  speed: number | null;
  /** Successes out of the jobs that ran to an end (cancelled ones left out), or null. */
  successRate: number | null;
  /** Average saving of a re-encoded file, or null without successes. */
  savedPerFile: number | null;
  /** Average time a job waited in the queue before it started, or null without jobs. */
  averageWait: number | null;
}

export function totalsView(t: TranscodeTotals): TotalsView {
  const saved = Math.max(0, t.sourceBytes - t.outputBytes);
  const ran = t.encoded + t.skipped + t.failed;
  const jobs = ran + t.cancelled;
  return {
    saved,
    savedShare: t.sourceBytes > 0 ? saved / t.sourceBytes : null,
    speed: t.encodeSeconds > 0 && t.mediaSeconds > 0 ? t.mediaSeconds / t.encodeSeconds : null,
    successRate: ran > 0 ? (t.encoded + t.skipped) / ran : null,
    savedPerFile: t.encoded > 0 ? saved / t.encoded : null,
    averageWait: jobs > 0 ? t.waitSeconds / jobs : null,
  };
}

/** What queued the jobs, as the breakdown names it. */
export const TRIGGER_LABELS: Record<TranscodeTrigger, string> = {
  Scan: 'Library scan', Import: 'After import', Manual: 'By hand', Forced: 'Forced by hand', Custom: 'By hand, own options',
};

const DAY_MS = 24 * 3600 * 1000;

/**
 * Re-encoding statistics over a period: totals, space saved per day (or month) and how each encoder, codec, rule,
 * library and trigger did. They are stored apart from the history, so removing jobs from it keeps them; admins can
 * reset them. Reloads when the queue changes, so a finished job shows up without a refresh.
 */
@Component({
  selector: 'kr-transcode-stats',
  imports: [BytesPipe, DurationPipe, DatePipe, DecimalPipe, PercentPipe],
  templateUrl: './transcode-stats.html',
  styleUrl: './transcode-stats.scss',
})
export class TranscodeStats implements OnInit {
  private readonly api = inject(Api);
  private readonly events = inject(Events);
  private readonly destroyRef = inject(DestroyRef);
  private readonly dialogs = inject(Dialogs);
  private readonly toasts = inject(Toasts);
  protected readonly isAdmin = inject(Auth).isAdmin;
  protected readonly triggerLabels = TRIGGER_LABELS;

  protected readonly periods = [
    { days: 7, label: '7 days' }, { days: 30, label: '30 days' }, { days: 90, label: '90 days' },
    { days: 365, label: 'Year' }, { days: 0, label: 'All time' },
  ];
  protected readonly days = signal(30);
  protected readonly stats = signal<TranscodeStatistics | null>(null);
  protected readonly error = signal<string | null>(null);
  /** The timeline bar under the pointer or focus. */
  protected readonly hovered = signal<number | null>(null);

  protected readonly totals = computed(() => {
    const s = this.stats();
    return s ? { ...s.totals, ...totalsView(s.totals), perDay: this.perDay(s) } : null;
  });
  protected readonly empty = computed(() => {
    const t = this.stats()?.totals;
    return !!t && t.encoded + t.skipped + t.failed + t.cancelled === 0;
  });

  /** Bars scaled to the busiest bucket, with the labels the axis shows. */
  protected readonly chart = computed(() => {
    const s = this.stats();
    if (!s || s.timeline.length === 0) return null;
    const max = Math.max(...s.timeline.map(b => b.savedBytes));
    const bars = s.timeline.map(b => ({ ...b, height: max > 0 ? (b.savedBytes / max) * 100 : 0 }));
    return { bars, max, monthly: s.bucket === 'month', first: s.timeline[0].start, last: s.timeline[s.timeline.length - 1].start };
  });
  protected readonly hoveredBar = computed(() => {
    const i = this.hovered();
    const c = this.chart();
    return i === null || !c ? null : c.bars[i] ?? null;
  });

  protected readonly encoders = computed(() => (this.stats()?.encoders ?? []).map(e => ({ ...e, view: totalsView(e.totals) })));
  protected readonly codecs = computed(() => (this.stats()?.codecs ?? []).map(c => ({ ...c, view: totalsView(c.totals) })));
  protected readonly rules = computed(() => (this.stats()?.rules ?? []).map(r => ({ ...r, view: totalsView(r.totals) })));
  protected readonly libraries = computed(() => (this.stats()?.libraries ?? []).map(l => ({ ...l, view: totalsView(l.totals) })));
  protected readonly triggers = computed(() => (this.stats()?.triggers ?? []).map(t => ({ ...t, view: totalsView(t.totals) })));

  ngOnInit() {
    merge(this.events.transcodeQueueUpdated, this.events.resynced).pipe(debounceTime(1000), takeUntilDestroyed(this.destroyRef))
      .subscribe(() => void this.load());
    void this.load();
  }

  protected setDays(days: number) {
    if (days === this.days()) return;
    this.days.set(days);
    this.hovered.set(null);
    void this.load();
  }

  protected async load() {
    const days = this.days();
    try {
      const stats = await this.api.transcodeStatistics(days);
      // A slower answer for a period no longer selected is dropped.
      if (days !== this.days()) return;
      this.stats.set(stats);
      this.error.set(null);
    } catch (e) {
      this.error.set(errorMessage(e));
    }
  }

  protected async reset() {
    const ok = await this.dialogs.confirm(
      'Forget every re-encoding statistic? The history is kept, but the figures start again from nothing.',
      { okLabel: 'Reset', danger: true });
    if (!ok) return;
    try {
      await this.api.resetTranscodeStatistics();
      this.toasts.show('Statistics reset');
      await this.load();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    }
  }

  /**
   * Average space saved per day over the period (all time: since the first re-encode counted, today included), or
   * null when nothing was saved.
   */
  private perDay(s: TranscodeStatistics) {
    const saved = Math.max(0, s.totals.sourceBytes - s.totals.outputBytes);
    if (saved === 0) return null;
    if (s.days) return saved / s.days;
    if (!s.since) return null;
    const days = Math.max(1, Math.ceil((Date.now() - new Date(s.since).getTime()) / DAY_MS));
    return saved / days;
  }

  /** Where the tooltip sits: over its bar, kept inside the chart. */
  protected tooltipLeft(index: number) {
    const count = this.chart()?.bars.length ?? 1;
    return Math.min(85, Math.max(15, ((index + 0.5) / count) * 100));
  }
}
