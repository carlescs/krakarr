import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { HistoryItem } from '../../core/models';
import { settle, setupTest, text } from '../../../testing/test-setup';
import { TitleHistory } from './title-history';

async function render(items: HistoryItem[]) {
  setupTest();
  const fixture = TestBed.createComponent(TitleHistory);
  fixture.componentRef.setInput('items', items);
  await settle(fixture);
  return { fixture, el: fixture.nativeElement as HTMLElement };
}

const grabbed: HistoryItem = { id: 1, eventType: 'Grabbed', date: '2026-11-01T20:00:00Z', sourceTitle: 'Some.Release.1080p' };
const failed: HistoryItem = { id: 2, eventType: 'DownloadFailed', date: '2026-11-02T20:00:00Z', sourceTitle: 'Other.Release', message: 'Stalled' };

const renamed: HistoryItem = { id: 3, eventType: 'Renamed', date: '2026-11-03T20:00:00Z', sourceTitle: 'Heat (1995).mkv', message: 'Renamed from heat.mkv' };

describe('TitleHistory', () => {
  it('starts collapsed and stays open when new events arrive', async () => {
    const { fixture, el } = await render([grabbed]);
    const details = el.querySelector('details')!;
    expect(details.open).toBe(false);

    el.querySelector('summary')!.click();
    expect(details.open).toBe(true);

    fixture.componentRef.setInput('items', [renamed, failed, grabbed]);
    await settle(fixture);
    expect(details.open).toBe(true);
    expect([...el.querySelectorAll('li')].map(li => text(li, '.badge'))).toEqual(['Renamed', 'Failed', 'Grabbed']);
    expect(text(el)).toContain('Stalled');
  });

  it('says when nothing has happened yet', async () => {
    const { el } = await render([]);
    expect(text(el)).toContain('Nothing yet.');
  });
});
