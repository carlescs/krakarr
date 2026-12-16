import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { EncoderCapability, TranscodeCapabilities } from '../../../core/models';
import { button, mockApi, settle, setupTest, text } from '../../../../testing/test-setup';
import { TranscodeEncoders } from './transcode-encoders';

const encoder = (name: string, extra: Partial<EncoderCapability> = {}): EncoderCapability => ({
  encoder: name, codec: 'Hevc', backend: 'Software', hardware: false, listed: true, works: true, tenBit: true, hdr: true, error: null, ...extra,
});
const caps = (extra: Partial<TranscodeCapabilities> = {}): TranscodeCapabilities => ({
  checkedAt: '2026-12-16T10:00:00Z', ffmpeg: '/usr/bin/ffmpeg', ffprobe: '/usr/bin/ffprobe', version: 'ffmpeg version 7.1', devices: [],
  encoders: [
    encoder('hevc_vaapi', { backend: 'Vaapi', hardware: true, works: false, tenBit: false, hdr: false, error: 'No /dev/dri render node (pass /dev/dri to the container)' }),
    encoder('av1_nvenc', { codec: 'Av1', backend: 'Nvenc', hardware: true, listed: false, works: false, error: 'Not in this ffmpeg build' }),
    encoder('libx265'), encoder('libsvtav1', { codec: 'Av1' }),
  ],
  error: null, ...extra,
});

describe('TranscodeEncoders', () => {
  it('lists what works and explains a missing GPU', async () => {
    const api = setupTest({ api: mockApi({ transcodeEncoders: async () => caps() }) });
    const fixture = TestBed.createComponent(TranscodeEncoders);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    expect(text(el)).toContain('/usr/bin/ffmpeg');
    expect(text(el)).toContain('No GPU is visible in the container');
    expect(text(el)).toContain('libx265');
    expect(text(el)).toContain('Works');
    expect(text(el)).toContain('Failed');
    expect(text(el)).toContain('No /dev/dri render node');
    expect(text(el)).toContain('Not in this build');
    expect(api.detectTranscodeEncoders).not.toHaveBeenCalled();
  });

  it('runs detection again and explains a missing ffmpeg', async () => {
    const api = setupTest({
      api: mockApi({
        transcodeEncoders: async () => caps({ devices: ['/dev/dri/renderD128'] }),
        detectTranscodeEncoders: async () => caps({ ffmpeg: null, encoders: [], error: 'ffmpeg was not found on PATH' }),
      }),
    });
    const fixture = TestBed.createComponent(TranscodeEncoders);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    expect(text(el)).toContain('A device is there but no hardware encoder passed its test');

    button(el, 'Test again').click();
    await settle(fixture);
    expect(api.detectTranscodeEncoders).toHaveBeenCalled();
    expect(text(el)).toContain('ffmpeg was not found on PATH');
    expect(text(el)).toContain('transcode');
  });

  it('points to the re-encoding image when ffmpeg has no encoders', async () => {
    const none = caps().encoders.map(e => ({ ...e, listed: false, works: false, error: 'Not in this ffmpeg build' }));
    setupTest({ api: mockApi({ transcodeEncoders: async () => caps({ encoders: none }) }) });
    const fixture = TestBed.createComponent(TranscodeEncoders);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    expect(text(el, '[data-no-encoders]')).toContain('latest-transcode');
    expect(text(el)).not.toContain('No GPU is visible');
  });
});
