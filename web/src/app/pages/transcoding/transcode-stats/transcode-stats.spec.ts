import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { Dialogs } from '../../../core/dialogs';
import { TranscodeStatistics, TranscodeTotals } from '../../../core/models';
import { button, mockApi, settle, setupTest, text } from '../../../../testing/test-setup';
import { TranscodeStats, totalsView } from './transcode-stats';

const GB = 1024 ** 3;
const totals = (extra: Partial<TranscodeTotals> = {}): TranscodeTotals => ({
  encoded: 0, skipped: 0, failed: 0, cancelled: 0, hardwareEncodes: 0, sourceBytes: 0, outputBytes: 0, encodeSeconds: 0, mediaSeconds: 0, waitSeconds: 0, maxSavedBytes: 0, ...extra,
});
const stats = (extra: Partial<TranscodeStatistics> = {}): TranscodeStatistics => {
  const all = totals({
    encoded: 4, skipped: 1, failed: 1, hardwareEncodes: 3, sourceBytes: 10 * GB, outputBytes: 4 * GB, encodeSeconds: 3600, mediaSeconds: 7200,
    waitSeconds: 6 * 600, maxSavedBytes: 3 * GB,
  });
  return {
    days: 30, bucket: 'day', since: '2026-11-01T10:00:00Z', totals: all,
    timeline: [
      { start: '2026-12-15', encoded: 1, skipped: 0, failed: 0, savedBytes: 2 * GB, encodeSeconds: 600 },
      { start: '2026-12-16', encoded: 0, skipped: 0, failed: 1, savedBytes: 0, encodeSeconds: 300 },
      { start: '2026-12-17', encoded: 3, skipped: 1, failed: 0, savedBytes: 4 * GB, encodeSeconds: 2700 },
    ],
    encoders: [
      { encoder: 'hevc_vaapi', hardware: true, totals: totals({ encoded: 3, hardwareEncodes: 3, sourceBytes: 8 * GB, outputBytes: 3 * GB, encodeSeconds: 1000, mediaSeconds: 6000 }) },
      { encoder: 'libx265', hardware: false, totals: totals({ encoded: 1, failed: 1, sourceBytes: 2 * GB, outputBytes: GB, encodeSeconds: 2600, mediaSeconds: 1200 }) },
    ],
    codecs: [{ sourceCodec: 'AVC', targetCodec: 'HEVC', totals: all }],
    rules: [{ rule: 'H.264 → HEVC', totals: all }],
    libraries: [{ libraryId: 3, name: 'Anime', totals: all }, { libraryId: null, name: null, totals: totals({ failed: 1 }) }],
    triggers: [{ trigger: 'Scan', totals: all }, { trigger: 'Import', totals: totals({ encoded: 1 }) }],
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
    expect(v.savedPerFile).toBe(20);
    expect(totalsView(totals({ encoded: 1, cancelled: 1, waitSeconds: 100 })).averageWait).toBe(50);
    expect(totalsView(totals())).toEqual({ saved: 0, savedShare: null, speed: null, successRate: null, savedPerFile: null, averageWait: null });
  });
});

describe('TranscodeStats', () => {
  it('shows totals, the timeline and the breakdowns', async () => {
    const api = setupTest({ role: 'Manager', api: mockApi({ transcodeStatistics: async () => stats() }) });
    const fixture = TestBed.createComponent(TranscodeStats);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    expect(api.transcodeStatistics).toHaveBeenCalledWith(30);
    expect(el.querySelector('[data-saved]')?.textContent).toContain('6.0 GB');
    expect(text(el)).toContain('60% of 10.0 GB');
    expect(text(el)).toContain('75% on the GPU');
    expect(el.querySelector('[data-speed]')?.textContent).toContain('2.0×');
    expect(el.querySelectorAll('[data-timeline] > button')).toHaveLength(3);
    expect(text(el.querySelector('[data-encoders]')!)).toContain('hevc_vaapi');
    expect(text(el.querySelector('[data-encoders]')!)).toContain('6.0×');
    expect(text(el.querySelector('[data-codecs]')!)).toContain('AVC → HEVC');
    expect(text(el.querySelector('[data-rules]')!)).toContain('H.264 → HEVC');
    expect(el.querySelector('[data-per-day]')?.textContent).toContain('204.8 MB');
    expect(el.querySelector('[data-per-file]')?.textContent).toContain('1.5 GB');
    expect(text(el)).toContain('at most 3.0 GB');
    expect(el.querySelector('[data-wait]')?.textContent).toContain('10m 0s');
    expect(text(el.querySelector('[data-libraries]')!)).toContain('Anime');
    expect(text(el.querySelector('[data-libraries]')!)).toContain('Unknown or deleted');
    expect(text(el.querySelector('[data-triggers]')!)).toContain('Library scan');
    expect(text(el.querySelector('[data-triggers]')!)).toContain('After import');
    expect(el.querySelector('[data-since]')).not.toBeNull();
    // Only admins reset the figures.
    expect(el.querySelector('[data-reset]')).toBeNull();

    (el.querySelectorAll('[data-timeline] > button')[2] as HTMLElement).dispatchEvent(new Event('mouseenter'));
    await settle(fixture);
    expect(text(el.querySelector('[data-tooltip]')!)).toContain('4.0 GB saved');
    expect(text(el.querySelector('[data-tooltip]')!)).toContain('1 not worth it');
    expect(text(el.querySelector('[data-tooltip]')!)).toContain('45m 0s encoding');
  });

  it('labels each bucket with its own day or month, whatever the time zone', async () => {
    const monthly = stats({
      days: 365, bucket: 'month',
      timeline: [
        { start: '2026-11-01', encoded: 0, skipped: 0, failed: 0, savedBytes: 0, encodeSeconds: 0 },
        { start: '2026-12-01', encoded: 3, skipped: 0, failed: 0, savedBytes: 4 * GB, encodeSeconds: 2700 },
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

  it('lets admins reset the statistics', async () => {
    vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValue(true);
    const api = setupTest({ api: mockApi({ transcodeStatistics: async () => stats(), resetTranscodeStatistics: async () => undefined }) });
    const fixture = TestBed.createComponent(TranscodeStats);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;

    (el.querySelector('[data-reset]') as HTMLElement).click();
    await settle(fixture);
    expect(api.resetTranscodeStatistics).toHaveBeenCalled();
    expect(api.transcodeStatistics).toHaveBeenCalledTimes(2);
  });
});
