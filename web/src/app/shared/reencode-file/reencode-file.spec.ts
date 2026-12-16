import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { button, mockApi, settle, setupTest } from '../../../testing/test-setup';
import { ReencodeFile } from './reencode-file';

const match = { movieFileId: 7, episodeFileId: null, movieId: 3, seriesId: null, title: 'Movie', fileName: 'Movie.x264.mkv',
  codec: 'AVC', resolution: 1080, dynamicRange: 'SDR', size: 2e9, rule: 'H.264 → HEVC', encoder: 'hevc_vaapi', hardware: true };
const result = (matches: typeof match[], queued = 0, reason: string | null = null) =>
  ({ checked: 1, matched: matches.length, queued, matches, reason });

describe('ReencodeFile', () => {
  it('offers to re-encode a file a rule matches and queues it', async () => {
    const api = setupTest({
      api: mockApi({
        previewTranscode: async () => result([match]),
        queueTranscode: async () => result([], 1),
      }),
    });
    const fixture = TestBed.createComponent(ReencodeFile);
    fixture.componentRef.setInput('movieFileId', 7);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    expect(api.previewTranscode).toHaveBeenCalledWith({ movieFileId: 7 });
    const reencode = button(el, 'Re-encode');
    expect(reencode.title).toContain('H.264 → HEVC');
    expect(reencode.title).toContain('hevc_vaapi');

    reencode.click();
    await settle(fixture);
    expect(api.queueTranscode).toHaveBeenCalledWith({ movieFileId: 7 });
    expect(el.querySelector('[data-reencode]')).toBeNull();
    expect(el.querySelector('[data-reencode-queued]')).not.toBeNull();
  });

  it('shows nothing when no rule matches the episode file', async () => {
    const api = setupTest({ api: mockApi({ previewTranscode: async () => result([], 0, 'H.264 → HEVC: already HEVC') }) });
    const fixture = TestBed.createComponent(ReencodeFile);
    fixture.componentRef.setInput('episodeFileId', 9);
    await settle(fixture);
    expect(api.previewTranscode).toHaveBeenCalledWith({ episodeFileId: 9 });
    expect((fixture.nativeElement as HTMLElement).querySelector('button')).toBeNull();
  });
});
