import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { button, mockApi, settle, setupTest, text, type } from '../../../testing/test-setup';
import { TranscodePanel } from './transcode-panel';

const result = (queued: number, reason: string | null = null) => ({
  checked: 3, matched: queued, queued, reason,
  matches: queued ? [{ movieFileId: null, episodeFileId: 9, movieId: null, seriesId: 4, title: 'Show', fileName: 'Show.S02E01.x264.mkv',
    codec: 'AVC', resolution: 1080, dynamicRange: 'SDR', size: 2e9, rule: 'Rule', encoder: 'libx265', hardware: false }] : [],
});

describe('TranscodePanel', () => {
  it('checks, queues one season and lists its jobs', async () => {
    const api = setupTest({
      api: mockApi({
        transcodeExclusion: async () => ({ movieId: null, seriesId: 4, excluded: false }),
        transcodeJobs: async () => ({ items: [], page: 1, pageSize: 20, total: 0 }),
        previewTranscode: async () => result(0, null),
        queueTranscode: async () => result(1),
      }),
    });
    const fixture = TestBed.createComponent(TranscodePanel);
    fixture.componentRef.setInput('seriesId', 4);
    fixture.componentRef.setInput('seasons', [1, 2]);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    expect(api.transcodeExclusion).toHaveBeenCalledWith({ seriesId: 4 });
    expect(api.transcodeJobs).toHaveBeenCalledWith({ status: 'active', page: 1, pageSize: 20, seriesId: 4 });

    button(el, 'Check').click();
    await settle(fixture);
    expect(api.previewTranscode).toHaveBeenCalledWith({ seriesId: 4 });
    expect(text(el)).toContain('No file matches a re-encoding rule.');

    type(el, 'select[aria-label="Season"]', '2: 2');
    api.transcodeJobs.mockResolvedValue({ items: [{ id: 5, title: 'Show', movieId: null, seriesId: 4, fileName: 'Show.S02E01.x264.mkv', status: 'Queued',
      trigger: 'Manual', ruleName: 'Rule', queued: '', started: null, finished: null, sourceCodec: 'AVC', targetCodec: 'HEVC', encoder: null,
      hardware: false, sourceSize: 1, outputSize: null, encodeSeconds: null, message: null, progress: null }], page: 1, pageSize: 20, total: 1 });
    button(el, 'Re-encode').click();
    await settle(fixture);
    expect(api.queueTranscode).toHaveBeenCalledWith({ seriesId: 4, seasonNumber: 2 });
    expect(text(el)).toContain('1 of 3 file(s) match');
    expect(text(el)).toContain('Queued Show.S02E01.x264.mkv → HEVC');
    expect(el.querySelector('a[href="/transcoding/queue"]')).not.toBeNull();
  });

  it('forces a movie through the first rule, whatever its conditions', async () => {
    const api = setupTest({
      api: mockApi({
        transcodeExclusion: async () => ({ movieId: 3, seriesId: null, excluded: false }),
        transcodeJobs: async () => ({ items: [], page: 1, pageSize: 20, total: 0 }),
        previewTranscode: async () => result(1),
        queueTranscode: async () => result(1),
      }),
    });
    const fixture = TestBed.createComponent(TranscodePanel);
    fixture.componentRef.setInput('movieId', 3);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;

    el.querySelector<HTMLInputElement>('input[aria-label="Force"]')!.click();
    await settle(fixture);
    button(el, 'Check').click();
    await settle(fixture);
    expect(api.previewTranscode).toHaveBeenCalledWith({ movieId: 3, force: true });
    button(el, 'Re-encode').click();
    await settle(fixture);
    expect(api.queueTranscode).toHaveBeenCalledWith({ movieId: 3, force: true });
  });

  it('marks a movie as never re-encoded', async () => {
    const api = setupTest({
      api: mockApi({
        transcodeExclusion: async () => ({ movieId: 3, seriesId: null, excluded: false }),
        transcodeJobs: async () => ({ items: [], page: 1, pageSize: 20, total: 0 }),
        setTranscodeExclusion: async () => ({ movieId: 3, seriesId: null, excluded: true }),
      }),
    });
    const fixture = TestBed.createComponent(TranscodePanel);
    fixture.componentRef.setInput('movieId', 3);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('select[aria-label="Season"]')).toBeNull();
    el.querySelector<HTMLInputElement>('input[type="checkbox"]')!.click();
    await settle(fixture);
    expect(api.setTranscodeExclusion).toHaveBeenCalledWith({ movieId: 3 }, true);
    expect(button(el, 'Re-encode').disabled).toBe(true);
  });
});
