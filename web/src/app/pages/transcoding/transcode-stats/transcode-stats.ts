import { DatePipe, DecimalPipe, PercentPipe } from '@angular/common';
import { Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { debounceTime, merge } from 'rxjs';
import { Api, errorMessage } from '../../../core/api';
import { Events } from '../../../core/events';
import { BytesPipe, DurationPipe } from '../../../core/format';
import { TranscodeStatistics, TranscodeTotals } from '../../../core/models';

/** Derived figures of a set of totals: space saved, share saved and encode speed (× realtime). */
export interface TotalsView {
  saved: number;
  /** Fraction of the originals' size saved, or null without successes. */
  savedShare: number | null;
  /** Video seconds encoded per second of work, or null when unknown. */
  speed: number | null;
  /** Successes out of the jobs that ran to an end (cancelled ones left out), or null. */
  successRate: number | null;
}

export function totalsView(t: TranscodeTotals): TotalsView {
  const saved = Math.max(0, t.sourceBytes - t.outputBytes);
  const ran = t.encoded + t.skipped + t.failed;
  return {
    saved,
    savedShare: t.sourceBytes > 0 ? saved / t.sourceBytes : null,
    speed: t.encodeSeconds > 0 && t.mediaSeconds > 0 ? t.mediaSeconds / t.encodeSeconds : null,
    successRate: ran > 0 ? (t.encoded + t.skipped) / ran : null,
  };
}

/**
 * Re-encoding statistics over a period: totals, space saved per day (or month) and how each encoder, codec and rule
 * did. Reloads when the queue changes, so a finished job shows up without a refresh.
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
    return s ? { ...s.totals, ...totalsView(s.totals) } : null;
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

  /** Where the tooltip sits: over its bar, kept inside the chart. */
  protected tooltipLeft(index: number) {
    const count = this.chart()?.bars.length ?? 1;
    return Math.min(85, Math.max(15, ((index + 0.5) / count) * 100));
  }
}
