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

  it('offers to force a movie no rule matches, and forces it', async () => {
    const api = setupTest({
      api: mockApi({
        transcodeExclusion: async () => ({ movieId: 3, seriesId: null, excluded: false }),
        transcodeJobs: async () => ({ items: [], page: 1, pageSize: 20, total: 0 }),
        queueTranscode: async () => ({ ...result(0, 'Rule: AVC isn\'t one of MPEG-2'), canForce: true }),
      }),
    });
    const fixture = TestBed.createComponent(TranscodePanel);
    fixture.componentRef.setInput('movieId', 3);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;

    button(el, 'Re-encode').click();
    await settle(fixture);
    expect(api.queueTranscode).toHaveBeenCalledWith({ movieId: 3 });
    expect(text(el, '[data-reason]')).toBe('Rule: AVC isn\'t one of MPEG-2');

    // Cancelling closes the dialog without queuing anything more.
    button(el, 'Cancel').click();
    await settle(fixture);
    expect(el.querySelector('kr-force-transcode')).toBeNull();
    expect(api.queueTranscode).toHaveBeenCalledTimes(1);

    button(el, 'Re-encode').click();
    await settle(fixture);
    api.queueTranscode.mockResolvedValue(result(1));
    button(el, 'Force re-encode').click();
    await settle(fixture);
    expect(api.queueTranscode).toHaveBeenLastCalledWith({ movieId: 3, force: true });
    expect(el.querySelector('kr-force-transcode')).toBeNull();
    expect(text(el)).toContain('1 of 3 file(s) match');
  });

  it('re-encodes a season with options chosen for the run', async () => {
    const api = setupTest({
      api: mockApi({
        transcodeExclusion: async () => ({ movieId: null, seriesId: 4, excluded: false }),
        transcodeJobs: async () => ({ items: [], page: 1, pageSize: 20, total: 0 }),
        transcodeRules: async () => [],
        transcodeEncoders: async () => ({ encoders: [] }),
        queueTranscode: async () => result(1),
      }),
    });
    const fixture = TestBed.createComponent(TranscodePanel);
    fixture.componentRef.setInput('seriesId', 4);
    fixture.componentRef.setInput('seasons', [1, 2]);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;

    type(el, 'select[aria-label="Season"]', '1: 1');
    el.querySelector<HTMLButtonElement>('[data-reencode-custom]')!.click();
    await settle(fixture);
    expect(text(el, 'kr-custom-transcode')).toContain('Re-encode season 1 with these options');
    el.querySelector<HTMLButtonElement>('[data-custom-queue]')!.click();
    await settle(fixture);
    expect(api.queueTranscode).toHaveBeenCalledWith(expect.objectContaining({ seriesId: 4, seasonNumber: 1, options: expect.objectContaining({ codec: 'Hevc' }) }));
    expect(el.querySelector('kr-custom-transcode')).toBeNull();
    expect(text(el)).toContain('1 of 3 file(s) match');
  });

  it('only reports a rejection forcing would not help', async () => {
    setupTest({
      api: mockApi({
        transcodeExclusion: async () => ({ movieId: 3, seriesId: null, excluded: false }),
        transcodeJobs: async () => ({ items: [], page: 1, pageSize: 20, total: 0 }),
        queueTranscode: async () => result(0, 'Already queued'),
      }),
    });
    const fixture = TestBed.createComponent(TranscodePanel);
    fixture.componentRef.setInput('movieId', 3);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    button(el, 'Re-encode').click();
    await settle(fixture);
    expect(el.querySelector('kr-force-transcode')).toBeNull();
    expect(text(el)).toContain('Already queued');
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
