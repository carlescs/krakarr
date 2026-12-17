import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap } from '@angular/router';
import { BehaviorSubject } from 'rxjs';
import { describe, expect, it } from 'vitest';
import { Events } from '../../core/events';
import { TranscodeStatus } from '../../core/models';
import { button, mockApi, settle, setupTest, text } from '../../../testing/test-setup';
import { TranscodingPage } from './transcoding';

const status = (extra: Partial<TranscodeStatus> = {}): TranscodeStatus => ({
  enabled: true, paused: false, inWindow: true, canPause: true, windowStart: null, windowEnd: null,
  stats: { savedBytes: 5 * 1024 ** 3, encoded: 12, failed: 1, skipped: 2, queued: 3, running: 1 }, ...extra,
});

function create(tab: string | null, role: 'Admin' | 'Manager' = 'Admin', api = mockApi({ transcodeStatus: async () => status() })) {
  const params = new BehaviorSubject(convertToParamMap(tab ? { tab } : {}));
  setupTest({ api, role, providers: [{ provide: ActivatedRoute, useValue: { paramMap: params, snapshot: { paramMap: params.value } } }] });
  const fixture = TestBed.createComponent(TranscodingPage);
  return { api, fixture, params, el: fixture.nativeElement as HTMLElement };
}

describe('TranscodingPage', () => {
  it('shows the status and stats, and pauses and resumes', async () => {
    const { api, fixture, el } = create(null, 'Admin', mockApi({
      transcodeStatus: async () => status(), pauseTranscoding: async () => undefined,
    }));
    await settle(fixture);
    expect(text(el)).toContain('Encoding 1 file(s)');
    expect(text(el)).toContain('5.0 GB');
    expect(text(el)).toContain('12');
    expect(text(el)).toContain('1 failed');
    expect(el.querySelector('kr-transcode-jobs')).not.toBeNull();

    api.transcodeStatus.mockResolvedValue(status({ paused: true }));
    button(el, 'Pause').click();
    await settle(fixture);
    expect(api.pauseTranscoding).toHaveBeenCalled();
    expect(text(el)).toContain('Paused');
    expect(button(el, 'Resume')).toBeTruthy();
  });

  it('opens the tab named in the URL; settings only for admins', async () => {
    const admin = create('settings');
    await settle(admin.fixture);
    expect(admin.el.querySelector('kr-transcode-settings')).not.toBeNull();
    expect(admin.el.querySelector('a[href="/transcoding/settings"]')).not.toBeNull();

    admin.params.next(convertToParamMap({ tab: 'encoders' }));
    await settle(admin.fixture);
    expect(admin.el.querySelector('kr-transcode-encoders')).not.toBeNull();

    admin.params.next(convertToParamMap({ tab: 'stats' }));
    await settle(admin.fixture);
    expect(admin.el.querySelector('kr-transcode-stats')).not.toBeNull();
    TestBed.resetTestingModule();

    const manager = create('settings', 'Manager');
    await settle(manager.fixture);
    expect(manager.el.querySelector('kr-transcode-settings')).toBeNull();
    expect(manager.el.querySelector('kr-transcode-jobs')).not.toBeNull();
    expect(manager.el.querySelector('a[href="/transcoding/settings"]')).toBeNull();
  });

  it('says when re-encoding is off and reloads the status on queue updates', async () => {
    const { api, fixture, el } = create('rules', 'Admin', mockApi({ transcodeStatus: async () => status({ enabled: false }) }));
    await settle(fixture);
    expect(text(el)).toContain('Re-encoding is off');
    expect(() => button(el, 'Scan library')).toThrow();

    api.transcodeStatus.mockResolvedValue(status({ inWindow: false, windowStart: '01:00', windowEnd: '06:00' }));
    TestBed.inject(Events).transcodeQueueUpdated.next();
    await new Promise(resolve => setTimeout(resolve, 350));
    await settle(fixture);
    expect(text(el)).toContain('Waiting for the window (01:00–06:00)');
  });
});
