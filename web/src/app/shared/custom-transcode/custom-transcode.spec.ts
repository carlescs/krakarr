import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { button, mockApi, settle, setupTest, text, type } from '../../../testing/test-setup';
import { TranscodeRule, TranscodeScanResult } from '../../core/models';
import { defaultTranscodeAction } from '../../core/transcoding';
import { CustomTranscodeDialog } from './custom-transcode';

const scan = (queued: number, reason: string | null = null): TranscodeScanResult => ({ checked: 2, matched: queued, queued, matches: [], reason });
const rule = (name: string, enabled: boolean, quality: number): TranscodeRule => ({
  name, enabled, conditions: {} as TranscodeRule['conditions'], action: { ...defaultTranscodeAction(), quality, speed: 'Slow' },
});

describe('CustomTranscodeDialog', () => {
  function create(rules: TranscodeRule[] = []) {
    const api = setupTest({
      api: mockApi({
        transcodeRules: async () => rules,
        transcodeEncoders: async () => ({
          encoders: [
            { encoder: 'libx265', codec: 'Hevc', backend: 'Software', hardware: false, listed: true, works: true, tenBit: true, hdr: true, error: null },
            { encoder: 'libsvtav1', codec: 'Av1', backend: 'Software', hardware: false, listed: true, works: true, tenBit: true, hdr: true, error: null },
            { encoder: 'hevc_vaapi', codec: 'Hevc', backend: 'Vaapi', hardware: true, listed: true, works: false, tenBit: false, hdr: false, error: 'no device' },
          ],
        }),
        previewTranscode: async () => scan(2),
        queueTranscode: async () => scan(1),
      }),
    });
    const fixture = TestBed.createComponent(CustomTranscodeDialog);
    fixture.componentRef.setInput('label', 'S01E01');
    fixture.componentRef.setInput('scope', { episodeFileId: 10 });
    const queued = vi.fn();
    const closed = vi.fn();
    fixture.componentInstance.queued.subscribe(queued);
    fixture.componentInstance.closed.subscribe(closed);
    return { api, fixture, root: fixture.nativeElement as HTMLElement, queued, closed };
  }

  it('starts from the first enabled rule and queues with the chosen options', async () => {
    const { api, fixture, root, queued } = create([rule('Off', false, 18), rule('On', true, 27)]);
    await settle(fixture);
    expect(text(root)).toContain('Re-encode S01E01 with these options');
    expect(root.querySelector<HTMLInputElement>('#custom-quality')!.value).toBe('27');

    // Only working encoders of the chosen codec are offered, and changing codec drops a named encoder.
    const encoders = () => [...root.querySelectorAll('#custom-encoder option')].map(o => o.textContent?.trim());
    expect(encoders()).toEqual(['Best available', 'libx265']);
    type(root, '#custom-encoder', '1: libx265');
    type(root, '#custom-codec', '1: Av1');
    await settle(fixture);
    expect(encoders()).toEqual(['Best available', 'libsvtav1']);
    type(root, '#custom-kbps', '3000');
    await settle(fixture);
    expect(root.querySelector<HTMLInputElement>('#custom-quality')!.disabled).toBe(true);

    root.querySelector<HTMLButtonElement>('[data-custom-check]')!.click();
    await settle(fixture);
    const options = { ...defaultTranscodeAction(), codec: 'Av1', encoder: null, quality: 27, speed: 'Slow', bitrateKbps: 3000 };
    expect(api.previewTranscode).toHaveBeenCalledWith({ episodeFileId: 10, options });
    expect(text(root, '[data-custom-preview]')).toBe('2 of 2 file(s) would be re-encoded.');

    root.querySelector<HTMLButtonElement>('[data-custom-queue]')!.click();
    await settle(fixture);
    expect(api.queueTranscode).toHaveBeenCalledWith({ episodeFileId: 10, options });
    expect(queued).toHaveBeenCalledWith(scan(1));
  });

  it('uses the defaults without rules, and cancels without queuing', async () => {
    const { api, fixture, root, closed } = create();
    await settle(fixture);
    expect(root.querySelector<HTMLInputElement>('#custom-quality')!.value).toBe('24');
    expect(text(root)).toContain('- HEVC');
    button(root, 'Cancel').click();
    expect(closed).toHaveBeenCalled();
    expect(api.queueTranscode).not.toHaveBeenCalled();
  });

  it('sends keepOriginal when Keep both files is checked', async () => {
    const { api, fixture, root } = create();
    await settle(fixture);
    const keepBoth = root.querySelector<HTMLInputElement>('[data-keep-original]')!;
    expect(keepBoth.checked).toBe(false);
    keepBoth.click();
    type(root, '#custom-codec', '1: Av1');
    await settle(fixture);
    expect(text(root)).toContain('- AV1');

    root.querySelector<HTMLButtonElement>('[data-custom-queue]')!.click();
    await settle(fixture);
    expect(api.queueTranscode).toHaveBeenCalledWith({
      episodeFileId: 10,
      options: { ...defaultTranscodeAction(), codec: 'Av1', keepOriginal: true },
    });
  });
});
