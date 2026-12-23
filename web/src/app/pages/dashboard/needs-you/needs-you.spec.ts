import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { Events } from '../../../core/events';
import { DashboardStats, RootFolder, TorrentStatus } from '../../../core/models';
import { settle, setupTest, text } from '../../../../testing/test-setup';
import { NeedsYou } from './needs-you';

async function render(importIssues: number, pending: number, folders: Partial<RootFolder>[] = [], downloads: Partial<TorrentStatus>[] = []) {
  setupTest({});
  TestBed.inject(Events).downloads.set(downloads as TorrentStatus[]);
  const fixture = TestBed.createComponent(NeedsYou);
  fixture.componentRef.setInput('stats', { activity: { importIssues }, requests: { pending } } as DashboardStats);
  fixture.componentRef.setInput('rootFolders', folders);
  await settle(fixture);
  return fixture.nativeElement as HTMLElement;
}

describe('NeedsYou', () => {
  it('is quiet when nothing is stuck', async () => {
    const el = await render(0, 0, [{ path: '/movies', accessible: true }]);
    expect(text(el)).toContain('Nothing right now.');
    expect(el.querySelector('[data-list="needs"]')).toBeNull();
  });

  it('lists what is stuck with where to deal with it', async () => {
    const el = await render(1, 2, [{ path: '/tv', accessible: false }], [{ state: 'Error' }, { state: 'Downloading' }]);
    const rows = [...el.querySelectorAll<HTMLElement>('[data-list="needs"] li')];
    expect(rows.map(r => text(r, 'span'))).toEqual([
      '/tv can’t be reached', '1 download stopped with an error', '1 download couldn’t be imported', '2 requests wait for approval',
    ]);
    expect(rows.map(r => r.querySelector('a')!.getAttribute('href'))).toEqual(['/settings/libraries', '/downloads', '/downloads', '/requests']);
  });
});
