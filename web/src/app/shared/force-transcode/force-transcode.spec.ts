import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { button, mockApi, settle, setupTest, text } from '../../../testing/test-setup';
import { TranscodeScanResult } from '../../core/models';
import { ForceTranscodeDialog, queuedMessage } from './force-transcode';

const scan = (queued: number, reason: string | null = null): TranscodeScanResult => ({ checked: 1, matched: queued, queued, matches: [], reason });

describe('ForceTranscodeDialog', () => {
  function create(queue: () => Promise<TranscodeScanResult>) {
    const api = setupTest({ api: mockApi({ queueTranscode: queue }) });
    const fixture = TestBed.createComponent(ForceTranscodeDialog);
    fixture.componentRef.setInput('label', 'S01E01');
    fixture.componentRef.setInput('scope', { episodeFileId: 10 });
    fixture.componentRef.setInput('reason', 'Rule: below 2160p');
    const forced = vi.fn();
    const closed = vi.fn();
    fixture.componentInstance.forced.subscribe(forced);
    fixture.componentInstance.closed.subscribe(closed);
    return { api, fixture, root: fixture.nativeElement as HTMLElement, forced, closed };
  }

  it('shows why no rule matched and forces the same scope', async () => {
    const { api, fixture, root, forced, closed } = create(async () => scan(1));
    await settle(fixture);
    expect(text(root)).toContain('No re-encoding rule matches S01E01');
    expect(text(root, '[data-reason]')).toBe('Rule: below 2160p');

    button(root, 'Force re-encode').click();
    await settle(fixture);
    expect(api.queueTranscode).toHaveBeenCalledWith({ episodeFileId: 10, force: true });
    expect(forced).toHaveBeenCalledWith(scan(1));
    expect(closed).not.toHaveBeenCalled();
  });

  it('cancels without queuing', async () => {
    const { api, fixture, root, closed } = create(async () => scan(1));
    await settle(fixture);
    button(root, 'Cancel').click();
    expect(closed).toHaveBeenCalled();
    expect(api.queueTranscode).not.toHaveBeenCalled();
  });

  it('words the result', () => {
    expect(queuedMessage(scan(1), 'S01E01')).toBe('S01E01 queued for re-encoding');
    expect(queuedMessage({ ...scan(3), checked: 5 })).toBe('3 file(s) queued for re-encoding');
    expect(queuedMessage(scan(0, 'Already queued'), 'S01E01')).toBe('Already queued');
    expect(queuedMessage(scan(0))).toBe('No file matches a re-encoding rule');
  });
});
