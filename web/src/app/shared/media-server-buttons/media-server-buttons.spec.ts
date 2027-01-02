import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { settle, setupTest, text } from '../../../testing/test-setup';
import { MediaServerButtons } from './media-server-buttons';

const link = (server: string, displayName: string) => ({ server, displayName, url: `https://${server}/item` });

async function render(links: ReturnType<typeof link>[], short: boolean) {
  setupTest();
  const fixture = TestBed.createComponent(MediaServerButtons);
  fixture.componentRef.setInput('links', links);
  fixture.componentRef.setInput('short', short);
  await settle(fixture);
  return [...(fixture.nativeElement as HTMLElement).querySelectorAll('a')].map(a => [text(a), a.getAttribute('href'), a.title]);
}

describe('MediaServerButtons', () => {
  it('names the servers, unless there is one and it is to be short', async () => {
    expect(await render([link('jellyfin', 'Jellyfin')], true)).toEqual([['Play', 'https://jellyfin/item', 'Open in Jellyfin']]);
    TestBed.resetTestingModule();
    expect((await render([link('jellyfin', 'Jellyfin')], false))[0][0]).toBe('Open in Jellyfin');
    TestBed.resetTestingModule();
    expect((await render([link('jellyfin', 'Jellyfin'), link('kodi', 'Kodi')], true)).map(a => a[0])).toEqual(['Open in Jellyfin', 'Open in Kodi']);
  });
});
