import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { Events } from '../../../core/events';
import { TranscodeJob, TranscodeStatus } from '../../../core/models';
import { mockApi, settle, setupTest, text } from '../../../../testing/test-setup';
import { DashboardTranscoding, JOB_PAGE_SIZE } from './transcoding';

function status(overrides: Partial<TranscodeStatus> = {}, stats: Partial<TranscodeStatus['stats']> = {}): TranscodeStatus {
  return {
    enabled: true, paused: false, inWindow: true, canPause: true, windowStart: null, windowEnd: null,
    stats: { savedBytes: 5 * 1024 ** 3, encoded: 12, failed: 0, skipped: 0, queued: 0, running: 0, ...stats }, ...overrides,
  };
}

function job(id: number, overrides: Partial<TranscodeJob> = {}): TranscodeJob {
  return {
    id, title: `Movie ${id}`, movieId: id, seriesId: null, fileName: `movie-${id}.mkv`, status: 'Queued', trigger: 'Scan', ruleName: null,
    queued: '2026-12-18T10:00:00Z', started: null, finished: null, sourceCodec: 'h264', targetCodec: 'hevc', encoder: null, hardware: false,
    sourceSize: 1024 ** 3, outputSize: null, encodeSeconds: null, message: null, progress: null, ...overrides,
  };
}

async function render(s: TranscodeStatus, jobs: TranscodeJob[] = []) {
  const api = setupTest({
    api: mockApi({
      transcodeStatus: async () => s,
      transcodeJobs: async () => ({ items: jobs, page: 1, pageSize: JOB_PAGE_SIZE, total: jobs.length }),
    }),
  });
  const fixture = TestBed.createComponent(DashboardTranscoding);
  await settle(fixture);
  return { api, fixture, el: fixture.nativeElement as HTMLElement };
}

describe('DashboardTranscoding', () => {
  it('shows the state, the queue with live progress and what was saved', async () => {
    const running = job(1, { status: 'Running', started: '2026-12-18T10:05:00Z', progress: { jobId: 1, stage: 'Encoding to HEVC', percent: 40, remainingSeconds: 600 } });
    const { api, fixture, el } = await render(status({}, { queued: 7, running: 1, failed: 2 }), [running, job(2), job(3)]);

    expect(api.transcodeJobs).toHaveBeenCalledWith({ status: 'active', page: 1, pageSize: JOB_PAGE_SIZE });
    expect(text(el.querySelector('[data-stat="transcode-state"]')!)).toBe('Encoding 1 file(s)');
    expect(text(el.querySelector('[data-stat="transcode-queue"]')!)).toBe('8');
    expect(text(el.querySelector('[data-stat="transcode-saved"]')!)).toContain('5');
    expect(text(el)).toContain('2 re-encodes failed');
    const rows = el.querySelectorAll('[data-list="transcode-jobs"] li');
    expect(rows).toHaveLength(3);
    expect(text(rows[0] as HTMLElement)).toContain('Encoding');
    expect(text(rows[0] as HTMLElement)).toContain('40 %');
    expect(text(rows[1] as HTMLElement)).toContain('Waiting');
    expect(text(el)).toContain('and 5 more');

    // Progress events move the running job's bar without a reload.
    TestBed.inject(Events).transcodeProgress.next({ jobId: 1, stage: 'Encoding to HEVC', percent: 75, remainingSeconds: 120 });
    await settle(fixture);
    expect(rows[0].querySelector('[role="progressbar"]')?.getAttribute('aria-valuenow')).toBe('75');
  });

  it('shows as many natural-height rows as fit the current list height', async () => {
    const jobs = Array.from({ length: 6 }, (_, i) => job(i + 1));
    const { fixture, el } = await render(status({}, { queued: 6 }), jobs);
    const list = el.querySelector<HTMLElement>('[data-list="transcode-jobs"]')!;
    const rows = [...list.querySelectorAll<HTMLElement>('li')];
    Object.defineProperty(list, 'clientHeight', { configurable: true, value: 100 });
    for (const row of rows) Object.defineProperty(row, 'offsetHeight', { configurable: true, value: 40 });

    window.dispatchEvent(new Event('resize'));
    await settle(fixture);
    expect(rows.filter(row => !row.classList.contains('invisible'))).toHaveLength(2);
    expect(text(el)).toContain('and 4 more');

    Object.defineProperty(list, 'clientHeight', { configurable: true, value: 200 });
    window.dispatchEvent(new Event('resize'));
    await settle(fixture);
    expect(rows.filter(row => !row.classList.contains('invisible'))).toHaveLength(5);
    expect(text(el)).toContain('and 1 more');
  });

  it('says when the queue is empty', async () => {
    const { el } = await render(status());
    expect(text(el.querySelector('[data-stat="transcode-state"]')!)).toBe('Idle');
    expect(text(el)).toContain('Nothing to re-encode');
  });

  it('hides itself while re-encoding is off and has never run', async () => {
    const { el } = await render(status({ enabled: false }, { savedBytes: 0, encoded: 0 }));
    expect(el.querySelector('[data-section="transcoding"]')).toBeNull();
  });

  it('stays while off when there is history to show', async () => {
    const { el } = await render(status({ enabled: false }));
    expect(text(el.querySelector('[data-stat="transcode-state"]')!)).toBe('Disabled');
  });
});
