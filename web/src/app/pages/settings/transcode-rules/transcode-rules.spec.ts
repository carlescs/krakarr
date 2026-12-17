import { Dialogs } from '../../../core/dialogs';
import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { TranscodeRule } from '../../../core/models';
import { button, mockApi, settle, setupTest, text, type } from '../../../../testing/test-setup';
import { TranscodeRules, newRule, toggle } from './transcode-rules';

const preset: TranscodeRule = { ...newRule('H.264 → AV1 (max savings)'), action: { ...newRule('x').action, codec: 'Av1', quality: 30 } };

function create(rules: TranscodeRule[] = []) {
  const api = setupTest({
    api: mockApi({
      transcodeRules: async () => rules,
      transcodePresets: async () => [preset],
      qualityProfiles: async () => [],
      rootFolders: async () => [],
      transcodeEncoders: async () => ({
        checkedAt: '', ffmpeg: 'ffmpeg', ffprobe: 'ffprobe', version: null, devices: [], error: null,
        encoders: [{ encoder: 'libx265', codec: 'Hevc', backend: 'Software', hardware: false, listed: true, works: true, tenBit: true, hdr: true, error: null }],
      }),
      saveTranscodeRules: async (r: TranscodeRule[]) => r,
      previewTranscode: async () => ({
        checked: 40, matched: 1, queued: 0, reason: null,
        matches: [{ movieFileId: 1, episodeFileId: null, movieId: 7, seriesId: null, title: 'Alien (1979)', fileName: 'Alien.1979.1080p.x264.mkv',
          codec: 'AVC', resolution: 1080, dynamicRange: 'SDR', size: 8e9, rule: 'Rule', encoder: 'libx265', hardware: false }],
      }),
    }),
  });
  const fixture = TestBed.createComponent(TranscodeRules);
  return { api, fixture, el: fixture.nativeElement as HTMLElement };
}

describe('TranscodeRules', () => {
  afterEach(() => vi.restoreAllMocks());

  it('toggles values in a list', () => {
    expect(toggle(['AVC'], 'HEVC')).toEqual(['AVC', 'HEVC']);
    expect(toggle(['AVC', 'HEVC'], 'AVC')).toEqual(['HEVC']);
  });

  it('adds and edits a rule, then saves the list', async () => {
    const { api, fixture, el } = create();
    await settle(fixture);
    expect(text(el)).toContain('No rules yet');

    button(el, 'Add rule').click();
    await settle(fixture);
    type(el, '#rule-name-0', 'Old TV');
    el.querySelector<HTMLButtonElement>('[aria-label="Codec is"] [aria-pressed]:not([aria-pressed="true"])')!.click(); // HEVC
    type(el, '#rule-maxres-0', '3: 720');
    type(el, '#rule-quality-0', '26');
    await settle(fixture);
    expect(text(el)).toContain('Unsaved changes');

    button(el, 'Save').click();
    await settle(fixture);
    const saved = api.saveTranscodeRules.mock.calls[0][0] as TranscodeRule[];
    expect(saved).toHaveLength(1);
    expect(saved[0].name).toBe('Old TV');
    expect(saved[0].conditions.codecs).toEqual(['AVC', 'HEVC']);
    expect(saved[0].conditions.maxResolution).toBe(720);
    expect(saved[0].conditions.dynamicRanges).not.toContain('DV');
    expect(saved[0].action.quality).toBe(26);
    expect(text(el)).not.toContain('Unsaved changes');
  });

  it('adds presets with unique names, reorders and deletes rules', async () => {
    const { api, fixture, el } = create([newRule('First')]);
    await settle(fixture);
    type(el, 'select[aria-label="Add a preset"]', preset.name);
    await settle(fixture);
    type(el, 'select[aria-label="Add a preset"]', preset.name);
    await settle(fixture);
    expect(text(el)).toContain('H.264 → AV1 (max savings) 2');

    el.querySelectorAll<HTMLButtonElement>('button[aria-label="Move up"]')[1].click();
    await settle(fixture);
    vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValue(true);
    button(el, 'Delete H.264 → AV1 (max savings) 2').click();
    await settle(fixture);
    button(el, 'Save').click();
    await settle(fixture);
    const saved = api.saveTranscodeRules.mock.calls[0][0] as TranscodeRule[];
    expect(saved.map(r => r.name)).toEqual(['H.264 → AV1 (max savings)', 'First']);
    expect(saved[0].action.codec).toBe('Av1');
  });

  it('previews the edited rules without saving them', async () => {
    const { api, fixture, el } = create([newRule('Rule')]);
    await settle(fixture);
    button(el, 'Preview').click();
    await settle(fixture);
    expect(api.previewTranscode).toHaveBeenCalledWith({}, [newRule('Rule')]);
    expect(api.saveTranscodeRules).not.toHaveBeenCalled();
    expect(text(el)).toContain('1 of 40 file(s) would be re-encoded');
    expect(el.querySelector('a[href="/movies/7"]')?.textContent).toContain('Alien (1979)');
  });
});
