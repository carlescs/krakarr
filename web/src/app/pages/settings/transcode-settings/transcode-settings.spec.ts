import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { TranscodeSettings } from '../../../core/models';
import { button, mockApi, settle, setupTest, type } from '../../../../testing/test-setup';
import { TranscodeSettingsForm } from './transcode-settings';

const settings = (extra: Partial<TranscodeSettings> = {}): TranscodeSettings => ({
  enabled: false, ffmpegPath: null, ffprobePath: null, cacheDirectory: null, hardwareDevice: null, workers: 1, softwareThreads: 0,
  lowPriority: true, windowStart: null, windowEnd: null, scanIntervalHours: 0, afterImport: false, ...extra,
});

describe('TranscodeSettingsForm', () => {
  it('saves the settings, trimming empty paths and the window', async () => {
    const api = setupTest({
      api: mockApi({ transcodeSettings: async () => settings(), saveTranscodeSettings: async (s: TranscodeSettings) => s }),
    });
    const fixture = TestBed.createComponent(TranscodeSettingsForm);
    let saved: TranscodeSettings | null = null;
    fixture.componentInstance.saved.subscribe(s => (saved = s));
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;

    el.querySelector<HTMLInputElement>('input[name="enabled"]')!.click();
    type(el, '#transcode-ffmpeg', ' /opt/ffmpeg/ffmpeg ');
    type(el, '#transcode-cache', '   ');
    type(el, '#transcode-workers', '2');
    el.querySelector<HTMLInputElement>('input[name="windowEnabled"]')!.click();
    await settle(fixture);
    type(el, 'input[name="windowStart"]', '01:00');
    type(el, 'input[name="windowEnd"]', '06:30');
    await settle(fixture);
    button(el, 'Save').click();
    await settle(fixture);

    expect(api.saveTranscodeSettings).toHaveBeenCalledWith(expect.objectContaining({
      enabled: true, ffmpegPath: '/opt/ffmpeg/ffmpeg', cacheDirectory: null, workers: 2, windowStart: '01:00', windowEnd: '06:30',
    }));
    expect(saved).not.toBeNull();
  });

  it('drops the window when it is turned off', async () => {
    const api = setupTest({
      api: mockApi({
        transcodeSettings: async () => settings({ windowStart: '01:00', windowEnd: '05:00' }),
        saveTranscodeSettings: async (s: TranscodeSettings) => s,
      }),
    });
    const fixture = TestBed.createComponent(TranscodeSettingsForm);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector<HTMLInputElement>('input[name="windowStart"]')?.value).toBe('01:00');
    el.querySelector<HTMLInputElement>('input[name="windowEnabled"]')!.click();
    await settle(fixture);
    button(el, 'Save').click();
    await settle(fixture);
    expect(api.saveTranscodeSettings).toHaveBeenCalledWith(expect.objectContaining({ windowStart: null, windowEnd: null }));
  });
});
