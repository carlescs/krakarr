import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { TranscodeStatistics, TranscodeTotals } from '../../../core/models';
import { button, mockApi, settle, setupTest, text } from '../../../../testing/test-setup';
import { TranscodeStats, totalsView } from './transcode-stats';

const GB = 1024 ** 3;
const totals = (extra: Partial<TranscodeTotals> = {}): TranscodeTotals => ({
  encoded: 0, skipped: 0, failed: 0, cancelled: 0, hardwareEncodes: 0, sourceBytes: 0, outputBytes: 0, encodeSeconds: 0, mediaSeconds: 0, ...extra,
});
const stats = (extra: Partial<TranscodeStatistics> = {}): TranscodeStatistics => {
  const all = totals({ encoded: 4, skipped: 1, failed: 1, hardwareEncodes: 3, sourceBytes: 10 * GB, outputBytes: 4 * GB, encodeSeconds: 3600, mediaSeconds: 7200 });
  return {
    days: 30, bucket: 'day', totals: all,
    timeline: [
      { start: '2026-12-15', encoded: 1, skipped: 0, failed: 0, savedBytes: 2 * GB },
      { start: '2026-12-16', encoded: 0, skipped: 0, failed: 1, savedBytes: 0 },
      { start: '2026-12-17', encoded: 3, skipped: 1, failed: 0, savedBytes: 4 * GB },
    ],
    encoders: [
      { encoder: 'hevc_vaapi', hardware: true, totals: totals({ encoded: 3, hardwareEncodes: 3, sourceBytes: 8 * GB, outputBytes: 3 * GB, encodeSeconds: 1000, mediaSeconds: 6000 }) },
      { encoder: 'libx265', hardware: false, totals: totals({ encoded: 1, failed: 1, sourceBytes: 2 * GB, outputBytes: GB, encodeSeconds: 2600, mediaSeconds: 1200 }) },
    ],
    codecs: [{ sourceCodec: 'AVC', targetCodec: 'HEVC', totals: all }],
    rules: [{ rule: 'H.264 → HEVC', totals: all }],
    ...extra,
  };
};

describe('totalsView', () => {
  it('derives savings, speed and success rate', () => {
    const v = totalsView(totals({ encoded: 3, skipped: 1, failed: 1, cancelled: 5, sourceBytes: 100, outputBytes: 40, encodeSeconds: 50, mediaSeconds: 100 }));
    expect(v.saved).toBe(60);
    expect(v.savedShare).toBeCloseTo(0.6);
    expect(v.speed).toBe(2);
    expect(v.successRate).toBeCloseTo(0.8);
    expect(totalsView(totals())).toEqual({ saved: 0, savedShare: null, speed: null, successRate: null });
  });
});

describe('TranscodeStats', () => {
  it('shows totals, the timeline and the breakdowns', async () => {
    const api = setupTest({ api: mockApi({ transcodeStatistics: async () => stats() }) });
    const fixture = TestBed.createComponent(TranscodeStats);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    expect(api.transcodeStatistics).toHaveBeenCalledWith(30);
    expect(el.querySelector('[data-saved]')?.textContent).toContain('6.0 GB');
    expect(text(el)).toContain('60% of 10.0 GB');
    expect(text(el)).toContain('75% on the GPU');
    expect(el.querySelector('[data-speed]')?.textContent).toContain('2.0×');
    expect(el.querySelectorAll('[data-timeline] > button').length).toBe(3);
    expect(text(el.querySelector('[data-encoders]')!)).toContain('hevc_vaapi');
    expect(text(el.querySelector('[data-encoders]')!)).toContain('6.0×');
    expect(text(el.querySelector('[data-codecs]')!)).toContain('AVC → HEVC');
    expect(text(el.querySelector('[data-rules]')!)).toContain('H.264 → HEVC');

    (el.querySelectorAll('[data-timeline] > button')[2] as HTMLElement).dispatchEvent(new Event('mouseenter'));
    await settle(fixture);
    expect(text(el.querySelector('[data-tooltip]')!)).toContain('4.0 GB saved');
    expect(text(el.querySelector('[data-tooltip]')!)).toContain('1 not worth it');
  });

  it('labels each bucket with its own day or month, whatever the time zone', async () => {
    const monthly = stats({
      days: 365, bucket: 'month',
      timeline: [
        { start: '2026-11-01', encoded: 0, skipped: 0, failed: 0, savedBytes: 0 },
        { start: '2026-12-01', encoded: 3, skipped: 0, failed: 0, savedBytes: 4 * GB },
      ],
    });
    setupTest({ api: mockApi({ transcodeStatistics: async () => monthly }) });
    const fixture = TestBed.createComponent(TranscodeStats);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    const bars = el.querySelectorAll('[data-timeline] > button');
    expect(bars[0].getAttribute('aria-label')).toMatch(/^November 2026:/);
    expect(bars[1].getAttribute('aria-label')).toMatch(/^December 2026:/);

    bars[1].dispatchEvent(new Event('mouseenter'));
    await settle(fixture);
    expect(text(el.querySelector('[data-tooltip]')!)).toContain('December 2026');
  });

  it('changes the period and says when nothing finished', async () => {
    const api = setupTest({ api: mockApi({ transcodeStatistics: async () => stats() }) });
    const fixture = TestBed.createComponent(TranscodeStats);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;

    api.transcodeStatistics.mockResolvedValue(stats({ days: null, bucket: 'month', totals: totals(), timeline: [], encoders: [], codecs: [], rules: [] }));
    button(el, 'All time').click();
    await settle(fixture);
    expect(api.transcodeStatistics).toHaveBeenLastCalledWith(0);
    expect(el.querySelector('[data-empty]')).not.toBeNull();
  });
});
