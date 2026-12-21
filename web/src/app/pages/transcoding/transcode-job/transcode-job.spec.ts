import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { Router } from '@angular/router';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { Dialogs } from '../../../core/dialogs';
import { Events } from '../../../core/events';
import { TranscodeJob, TranscodeJobDetail, TranscodeTotals } from '../../../core/models';
import { button, mockApi, settle, setupTest, text } from '../../../../testing/test-setup';
import { TranscodeJobPage, bitrate } from './transcode-job';

const totals = (extra: Partial<TranscodeTotals> = {}): TranscodeTotals => ({
  encoded: 10, skipped: 0, failed: 0, cancelled: 0, hardwareEncodes: 0, sourceBytes: 100, outputBytes: 60,
  encodeSeconds: 100, mediaSeconds: 100, waitSeconds: 0, maxSavedBytes: 0, ...extra,
});

const job = (extra: Partial<TranscodeJob> = {}): TranscodeJob => ({
  id: 7, title: 'Dune (2021)', movieId: 3, seriesId: null, fileName: 'Dune.mkv', status: 'Succeeded', trigger: 'Scan', ruleName: 'H.264 → HEVC',
  queued: '2026-12-01T10:00:00Z', started: '2026-12-01T11:00:00Z', finished: '2026-12-01T12:00:00Z', sourceCodec: 'AVC', targetCodec: 'HEVC',
  encoder: 'hevc_vaapi', hardware: true, sourceSize: 8_000_000_000, outputSize: 2_000_000_000, encodeSeconds: 3600, message: null, progress: null, ...extra,
});

const detail = (extra: Partial<TranscodeJob> = {}, rest: Partial<TranscodeJobDetail> = {}): TranscodeJobDetail => ({
  job: job(extra), sourcePath: '/movies/Dune (2021)/Dune.mkv', durationSeconds: 9000, inLibrary: true,
  comparison: { all: totals(), encoder: totals({ encoded: 4, outputBytes: 50, mediaSeconds: 300 }), codecs: totals({ encoded: 6 }) },
  ...rest,
});

function create(api = mockApi({ transcodeJob: async () => detail() })) {
  setupTest({ api });
  const fixture = TestBed.createComponent(TranscodeJobPage);
  fixture.componentRef.setInput('id', 7);
  return { api, fixture, el: fixture.nativeElement as HTMLElement };
}

describe('TranscodeJobPage', () => {
  afterEach(() => vi.restoreAllMocks());

  it('shows what the job did, with its sizes, timeline and comparison charts', async () => {
    const { api, fixture, el } = create();
    await settle(fixture);
    expect(api.transcodeJob).toHaveBeenCalledWith(7);
    expect(text(el, '[data-title]')).toBe('Dune (2021)');
    expect(el.querySelector('[data-title] a')?.getAttribute('href')).toBe('/movies/3');
    expect(text(el, '[data-status]')).toBe('Done');
    expect(text(el, '[data-path]')).toBe('/movies/Dune (2021)/Dune.mkv');
    expect(text(el, '[data-saved]')).toBe('5.6 GB');
    expect(text(el)).toContain('75% of the original');
    // 9000 s of video in 3600 s.
    expect(text(el, '[data-speed]')).toBe('2.5×');
    expect(text(el, '[data-wait]')).toBe('1h 0m');

    // Sizes: 8 GB at 2.5 h is 7.1 Mb/s, 2 GB is 1.8 Mb/s.
    const size = el.querySelector('[data-size-chart]') as HTMLElement;
    expect(text(size)).toContain('Original');
    expect(text(size)).toContain('7.1 → 1.8 Mb/s');
    const bars = size.querySelectorAll<HTMLElement>('button > div:last-child > div');
    expect(bars[0].style.width).toBe('100%');
    expect(bars[1].style.width).toBe('25%');

    // Timeline: an hour waiting, an hour running.
    const time = el.querySelector('[data-time-chart]') as HTMLElement;
    const wait = time.querySelector<HTMLElement>('[aria-label^="Waiting"]')!;
    expect(wait.style.width).toBe('50%');
    wait.dispatchEvent(new Event('mouseenter'));
    await settle(fixture);
    expect(text(time, '[data-tooltip]')).toContain('Waiting in the queue');

    // Compared with the stored totals: 75 % saved against 50 % (same encoder), 40 % (codecs and all).
    const saved = el.querySelector('[data-chart="saved"]') as HTMLElement;
    expect([...saved.querySelectorAll('button')].map(b => b.getAttribute('aria-label'))).toEqual([
      'This job: 75%', 'hevc_vaapi: 50% over 4 re-encodes', 'AVC → HEVC: 40% over 6 re-encodes', 'All re-encodes: 40% over 10 re-encodes',
    ]);
    const speed = el.querySelector('[data-chart="speed"]') as HTMLElement;
    expect(text(speed)).toContain('3.0×');

    expect(text(el, '[data-details]')).toContain('Library scan');
    expect(text(el, '[data-details]')).not.toContain('no longer in the library');
  });

  it('follows a running job live and stops it', async () => {
    vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValue(true);
    const running = detail({ status: 'Running', finished: null, outputSize: null, encodeSeconds: null,
      progress: { jobId: 7, stage: 'Encoding', percent: 10, remainingSeconds: 600 } });
    const { api, fixture, el } = create(mockApi({ transcodeJob: async () => running, deleteTranscodeJob: async () => undefined }));
    await settle(fixture);
    expect(el.querySelector('[role="progressbar"]')?.getAttribute('aria-valuenow')).toBe('10');
    expect(el.querySelector('[data-size-chart]')).toBeNull();
    TestBed.inject(Events).transcodeProgress.next({ jobId: 7, stage: 'Encoding', percent: 64, remainingSeconds: 60 });
    TestBed.inject(Events).transcodeProgress.next({ jobId: 8, stage: 'Other', percent: 1, remainingSeconds: null });
    await settle(fixture);
    expect(el.querySelector('[role="progressbar"]')?.getAttribute('aria-valuenow')).toBe('64');

    button(el, 'Stop').click();
    await settle(fixture);
    expect(api.deleteTranscodeJob).toHaveBeenCalledWith(7);
  });

  it('retries a failed job and removes a finished one, going back to the history', async () => {
    vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValue(true);
    const { api, fixture, el } = create(mockApi({
      transcodeJob: async () => detail({ status: 'Failed', outputSize: null, encodeSeconds: null, message: 'ffmpeg exited with 1' }, { inLibrary: false }),
      retryTranscodeJob: async () => undefined, deleteTranscodeJob: async () => undefined,
    }));
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    await settle(fixture);
    expect(text(el, '[data-message]')).toBe('ffmpeg exited with 1');
    expect(text(el, '[data-details]')).toContain('no longer in the library');
    expect(el.querySelector('[data-comparison]')).toBeNull();

    button(el, 'Retry').click();
    await settle(fixture);
    expect(api.retryTranscodeJob).toHaveBeenCalledWith(7);

    button(el, 'Remove').click();
    await settle(fixture);
    expect(api.deleteTranscodeJob).toHaveBeenCalledWith(7);
    expect(navigate).toHaveBeenCalledWith(['/transcoding', 'history']);
  });

  it('shows the options of a run given its own', async () => {
    const options = { codec: 'Av1' as const, preference: 'SoftwareOnly' as const, encoder: null, quality: 30, bitrateKbps: null, speed: 'Slow' as const,
      tenBit: true, forceMkv: false, minSavingsPercent: 5, keepOriginal: true };
    const { fixture, el } = create(mockApi({ transcodeJob: async () => detail({ trigger: 'Custom', ruleName: 'Custom' }, { options }) }));
    await settle(fixture);
    expect(text(el, '[data-details]')).toContain('By hand, own options');
    expect(text(el, '[data-options]')).toBe('AV1, quality 30, Slow, software only, 10-bit, keep both files, keep if ≥ 5 % smaller');
    expect(text(el)).toContain('Size difference');
    expect(text(el)).toContain('both kept');
  });

  it('says when the job is gone', async () => {
    const { fixture, el } = create(mockApi({ transcodeJob: async () => { throw new HttpErrorResponse({ status: 404 }); } }));
    await settle(fixture);
    expect(text(el, '[data-missing]')).toContain('no longer in the queue or the history');
  });

  it('works out bitrates only when both size and length are known', () => {
    expect(bitrate(1_000_000, 8)).toBe(1_000_000);
    expect(bitrate(null, 8)).toBeNull();
    expect(bitrate(1000, 0)).toBeNull();
  });
});
