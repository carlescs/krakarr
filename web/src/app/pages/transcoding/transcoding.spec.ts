import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap } from '@angular/router';
import { BehaviorSubject } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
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

  it('opens the tab named in the URL', async () => {
    const admin = create('history');
    await settle(admin.fixture);
    expect(admin.el.querySelector('kr-transcode-jobs')).not.toBeNull();
    expect([...admin.el.querySelectorAll('a[href^="/transcoding/"]')].map(a => text(a as HTMLElement))).toEqual(['Queue', 'History', 'Stats']);

    admin.params.next(convertToParamMap({ tab: 'stats' }));
    await settle(admin.fixture);
    expect(admin.el.querySelector('kr-transcode-stats')).not.toBeNull();
  });

  it('sends admins from the old configuration tabs to the settings', async () => {
    const admin = create('encoders');
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    await settle(admin.fixture);
    expect(navigate).toHaveBeenCalledWith(['/settings', 'encoders'], { replaceUrl: true });
    admin.params.next(convertToParamMap({ tab: 'settings' }));
    expect(navigate).toHaveBeenCalledWith(['/settings', 'reencoding'], { replaceUrl: true });
    admin.params.next(convertToParamMap({ tab: 'rules' }));
    expect(navigate).toHaveBeenCalledWith(['/settings', 'reencoding-rules'], { replaceUrl: true });
    TestBed.resetTestingModule();

    const manager = create('rules', 'Manager');
    const managerNavigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    await settle(manager.fixture);
    expect(managerNavigate).not.toHaveBeenCalled();
    expect(manager.el.querySelector('kr-transcode-jobs')).not.toBeNull();
  });

  it('points admins, and only them, to the settings when re-encoding is off', async () => {
    const admin = create(null, 'Admin', mockApi({ transcodeStatus: async () => status({ enabled: false }) }));
    await settle(admin.fixture);
    expect(admin.el.querySelector('a[href="/settings/reencoding"]')).not.toBeNull();
    expect(admin.el.querySelector('a[href="/settings/encoders"]')).not.toBeNull();
    TestBed.resetTestingModule();

    const manager = create(null, 'Manager', mockApi({ transcodeStatus: async () => status({ enabled: false }) }));
    await settle(manager.fixture);
    expect(manager.el.querySelector('a[href="/settings/reencoding"]')).toBeNull();
    expect(text(manager.el)).toContain('An administrator can turn it on');
  });

  it('says when re-encoding is off and reloads the status on queue updates', async () => {
    const { api, fixture, el } = create('history', 'Admin', mockApi({ transcodeStatus: async () => status({ enabled: false }) }));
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
