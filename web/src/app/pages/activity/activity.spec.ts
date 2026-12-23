import { CdkVirtualScrollViewport } from '@angular/cdk/scrolling';
import { Dialogs } from '../../core/dialogs';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { By } from '@angular/platform-browser';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { Events } from '../../core/events';
import { CommandInfo } from '../../core/models';
import { SEARCH_DEBOUNCE_MS } from '../../core/paged-list';
import { button, mockApi, settle, setupTest, text } from '../../../testing/test-setup';
import { ActivityPage } from './activity';

const viewport = (fixture: ComponentFixture<unknown>) =>
  fixture.debugElement.query(By.directive(CdkVirtualScrollViewport)).componentInstance as CdkVirtualScrollViewport;

describe('ActivityPage', () => {
  afterEach(() => vi.restoreAllMocks());

  it('lists history and tasks and follows live updates', async () => {
    const api = setupTest({
      api: mockApi({
        history: async () => ({ total: 2, items: [
          { id: 1, eventType: 'Imported', sourceTitle: 'Alien.1979.1080p', movieId: 3, quality: 'Bluray-1080p', date: '2026-01-01T00:00:00Z' },
          { id: 2, eventType: 'DownloadFailed', sourceTitle: 'Severance.S01E01', seriesId: 4, message: 'Stalled', date: '2026-01-01T00:00:00Z' },
        ] }),
        commands: async () => [{ id: 'c1', name: 'RSS sync', status: 'Running', queued: '2026-01-01T00:00:00Z' }],
      }),
    });
    const fixture = TestBed.createComponent(ActivityPage);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    expect(api.history).toHaveBeenCalledWith({ sort: 'date', desc: true, page: 1, pageSize: 100 });
    expect(el.querySelector('a[href="/movies/3"]')?.textContent).toContain('Alien.1979.1080p');
    expect(el.querySelector('a[href="/series/4"]')).not.toBeNull();
    expect(text(el)).toContain('Failed');
    expect(text(el)).toContain('Stalled');
    expect(text(el)).toContain('RSS sync');

    TestBed.inject(Events).commandUpdated.next({ id: 'c2', name: 'Refresh movies', status: 'Queued', queued: '2026-01-01T00:00:00Z' } as CommandInfo);
    await settle(fixture);
    expect(text(el)).toContain('Refresh movies');
  });

  it('sorts, filters and pages history on the server', async () => {
    const entry = (id: number) => ({ id, eventType: 'Grabbed', sourceTitle: `Release.${id}`, date: '2026-01-01T00:00:00Z' });
    const api = setupTest({
      providers: [{ provide: SEARCH_DEBOUNCE_MS, useValue: 0 }],
      api: mockApi({
        history: async () => ({ total: 250, page: 1, pageSize: 100, items: [entry(1), entry(2)] }),
        commands: async () => [],
      }),
    });
    const fixture = TestBed.createComponent(ActivityPage);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    expect(api.history).toHaveBeenCalledTimes(1);
    expect(text(el)).not.toContain('Page 1 of');

    // Scrolling further down loads the next page.
    viewport(fixture).setRenderedRange({ start: 150, end: 160 });
    await settle(fixture);
    expect(api.history).toHaveBeenLastCalledWith({ sort: 'date', desc: true, page: 2, pageSize: 100 });
    viewport(fixture).setRenderedRange({ start: 0, end: 10 });
    await settle(fixture);

    // A new sort goes back to the first page.
    button(el, 'Release').click();
    await settle(fixture);
    expect(api.history).toHaveBeenLastCalledWith({ sort: 'release', desc: false, page: 1, pageSize: 100 });
    expect(el.querySelector('th[aria-sort="ascending"]')?.textContent).toContain('Release');

    const select = el.querySelector<HTMLSelectElement>('select[aria-label="Event type"]')!;
    select.value = 'DownloadFailed';
    select.dispatchEvent(new Event('change'));
    await settle(fixture);
    expect(api.history).toHaveBeenLastCalledWith({ sort: 'release', desc: false, eventType: 'DownloadFailed', page: 1, pageSize: 100 });

    const search = el.querySelector<HTMLInputElement>('input[aria-label="Search history"]')!;
    search.value = ' alien ';
    search.dispatchEvent(new Event('input'));
    await settle(fixture);
    expect(api.history).toHaveBeenLastCalledWith({ sort: 'release', desc: false, eventType: 'DownloadFailed', q: 'alien', page: 1, pageSize: 100 });
  });

  it('says when a filter hides every entry', async () => {
    setupTest({ api: mockApi({ history: async () => ({ total: 0, items: [] }), commands: async () => [] }) });
    const fixture = TestBed.createComponent(ActivityPage);
    await settle(fixture);
    const select = (fixture.nativeElement as HTMLElement).querySelector<HTMLSelectElement>('select[aria-label="Event type"]')!;
    select.value = 'Imported';
    select.dispatchEvent(new Event('change'));
    await settle(fixture);
    expect(text(fixture.nativeElement)).toContain('No history matches the filter.');
  });

  it('shows empty states', async () => {
    setupTest({ api: mockApi({ history: async () => ({ total: 0, items: [] }), commands: async () => [] }) });
    const fixture = TestBed.createComponent(ActivityPage);
    await settle(fixture);
    expect(text(fixture.nativeElement)).toContain('No history yet.');
    expect(text(fixture.nativeElement)).toContain('No recent tasks.');
  });

  it('blocklists a grabbed release from history', async () => {
    const api = setupTest({
      api: mockApi({
        history: async () => ({ total: 2, items: [
          { id: 5, eventType: 'Grabbed', sourceTitle: 'Alien.1979.1080p.FAKE', movieId: 3, date: '2026-01-01T00:00:00Z' },
          { id: 6, eventType: 'Imported', sourceTitle: 'Heat.1995.1080p', movieId: 4, date: '2026-01-01T00:00:00Z' },
        ] }),
        commands: async () => [],
        blocklistHistory: async () => undefined,
      }),
    });
    const fixture = TestBed.createComponent(ActivityPage);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelectorAll('button[aria-label^="Blocklist "]')).toHaveLength(1); // not for imports
    vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValue(true);
    button(el, 'Blocklist Alien.1979.1080p.FAKE').click();
    await settle(fixture);
    expect(api.blocklistHistory).toHaveBeenCalledWith(5);
  });

  it('lists, scrolls, removes and clears blocklisted releases', async () => {
    const entry = (id: number) => ({ id, sourceTitle: `Release.${id}`, episodeIds: [], date: '2026-01-01T00:00:00Z' });
    const api = setupTest({
      api: mockApi({
        history: async () => ({ total: 0, items: [] }),
        commands: async () => [],
        blocklist: async () => ({ total: 150, items: [
          { ...entry(1), movieId: 3, mediaTitle: 'Alien', reason: 'Import failed: download contains executables', indexer: 'Tracker', quality: 'Bluray-1080p' },
          { ...entry(2), seriesId: 4, mediaTitle: 'Dark' },
        ] }),
        deleteBlocklistEntry: async () => undefined,
        clearBlocklist: async () => undefined,
      }),
    });
    const fixture = TestBed.createComponent(ActivityPage);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    expect(api.blocklist).not.toHaveBeenCalled(); // loaded on demand

    button(el, 'Blocklist').click();
    await settle(fixture);
    expect(api.blocklist).toHaveBeenCalledWith(1, 100);
    expect(el.querySelector('a[href="/movies/3"]')?.textContent).toContain('Alien');
    expect(el.querySelector('a[href="/series/4"]')?.textContent).toContain('Dark');
    expect(text(el)).toContain('download contains executables');

    viewport(fixture).setRenderedRange({ start: 120, end: 130 });
    await settle(fixture);
    expect(api.blocklist).toHaveBeenLastCalledWith(2, 100);
    viewport(fixture).setRenderedRange({ start: 0, end: 10 });
    await settle(fixture);

    button(el, 'Remove Release.1 from the blocklist').click();
    await settle(fixture);
    expect(api.deleteBlocklistEntry).toHaveBeenCalledWith(1);

    vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValue(true);
    button(el, 'Clear all').click();
    await settle(fixture);
    expect(api.clearBlocklist).toHaveBeenCalled();
    expect(api.blocklist).toHaveBeenLastCalledWith(1, 100);
  });

  it('shows an empty blocklist', async () => {
    setupTest({ api: mockApi({ history: async () => ({ total: 0, items: [] }), commands: async () => [], blocklist: async () => ({ total: 0, items: [] }) }) });
    const fixture = TestBed.createComponent(ActivityPage);
    await settle(fixture);
    button(fixture.nativeElement, 'Blocklist').click();
    await settle(fixture);
    expect(text(fixture.nativeElement)).toContain('No blocklisted releases.');
  });
});
