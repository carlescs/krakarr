import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap } from '@angular/router';
import { of } from 'rxjs';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { Dialogs } from '../../core/dialogs';
import { Events } from '../../core/events';
import { CommandInfo, WantedItem, WantedList, WantedQuery } from '../../core/models';
import { SEARCH_DEBOUNCE_MS } from '../../core/paged-list';
import { button, mockApi, settle, setupTest, text, type } from '../../../testing/test-setup';
import { WantedPage } from './wanted';

const item = (id: number, title: string, extra: Partial<WantedItem> = {}): WantedItem => ({ id, movieId: id, title, year: 1999, scoreBelow: false, downloading: false, ...extra });
const episode = (id: number, title: string, extra: Partial<WantedItem> = {}) =>
  item(id, 'Dark', { movieId: null, seriesId: 4, seasonNumber: 1, episodeNumber: id, episodeTitle: title, airDate: '2026-01-05', ...extra });
const DATA: Record<WantedList, Record<'movies' | 'episodes', WantedItem[]>> = {
  missing: { movies: [item(1, 'Alien'), item(2, 'Heat', { downloading: true })], episodes: [episode(1, 'Secrets'), episode(2, 'Lies')] },
  cutoff: { movies: [item(3, 'Ronin', { quality: 'WEBDL-720p', cutoff: 'Bluray-1080p' }), item(5, 'Tron', { quality: 'Bluray-1080p', cutoff: 'Bluray-1080p', scoreBelow: true })], episodes: [] },
};

async function render(params: Record<string, string> = {}) {
  const map = convertToParamMap(params);
  const api = setupTest({
    api: mockApi({
      wanted: async (list: WantedList, q: WantedQuery & { page: number; pageSize: number }) => {
        const all = DATA[list][q.type];
        const items = all.filter(w => w.title.toLowerCase().includes((q.q ?? '').toLowerCase()));
        return { items, page: q.page, pageSize: q.pageSize, total: items.length, libraryTotal: all.length };
      },
      wantedCounts: async () => ({ missing: { movies: 2, episodes: 2 }, cutoff: { movies: 2, episodes: 0 } }),
      searchWanted: async () => ({ id: 'c', name: 'Search' }),
    }),
    providers: [
      { provide: SEARCH_DEBOUNCE_MS, useValue: 0 },
      { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: map }, queryParamMap: of(map) } },
    ],
  });
  const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
  const fixture = TestBed.createComponent(WantedPage);
  await settle(fixture);
  await settle(fixture);
  const el = fixture.nativeElement as HTMLElement;
  const click = async (label: string) => { button(el, label).click(); await settle(fixture); };
  const titles = () => [...el.querySelectorAll('tbody a')].map(a => text(a as HTMLElement));
  return { api, el, fixture, navigate, click, titles };
}

describe('WantedPage', () => {
  afterEach(() => vi.restoreAllMocks());

  it('lists missing movies and searches for one', async () => {
    const { api, el, click, titles } = await render();
    expect(api.wanted).toHaveBeenCalledWith('missing', { type: 'movies', q: undefined, page: 1, pageSize: 60 });
    expect(titles()).toEqual(['Alien', 'Heat']);
    expect(el.querySelector('tbody a')?.getAttribute('href')).toBe('/movies/1');
    expect([...el.querySelectorAll('[role="radio"]')].map(r => text(r as HTMLElement))).toEqual(['Movies 2', 'Episodes 2']);
    // Already downloading: nothing to search for.
    expect(button(el, 'Search and download Heat').disabled).toBe(true);
    await click('Search and download Alien');
    expect(api.searchWanted).toHaveBeenCalledWith('missing', 'movies', [1], undefined);
  });

  it('switches lists, keeps them in the URL and drops the selection', async () => {
    const { api, el, navigate, click, titles } = await render();
    el.querySelector<HTMLInputElement>('[aria-label="Select Alien"]')!.click();
    await click('Episodes');
    expect(api.wanted).toHaveBeenLastCalledWith('missing', { type: 'episodes', q: undefined, page: 1, pageSize: 60 });
    expect(navigate).toHaveBeenLastCalledWith([], expect.objectContaining({ queryParams: expect.objectContaining({ list: null, type: 'episodes' }) }));
    expect(titles()).toEqual(['Dark', 'Dark']);
    expect(text(el, 'tbody')).toContain('S01E01');
    expect(text(el, 'tbody')).toContain('Secrets');
    expect(el.querySelector('[role="toolbar"]')).toBeNull(); // episode 1 is not the movie 1 that was selected

    await click('Below cutoff');
    expect(text(el)).toContain("Every downloaded episode meets its quality profile's cutoff.");
    await click('Movies');
    expect(text(el, 'tbody')).toContain('WEBDL-720p → Bluray-1080p');
    expect(text(el, 'tbody')).toContain('low format score');
  });

  it('opens the list the URL asks for, filtered', async () => {
    const { api, el, fixture, titles } = await render({ list: 'cutoff', q: 'ron', sort: 'quality', desc: 'true' });
    expect(api.wanted).toHaveBeenCalledTimes(1);
    expect(api.wanted).toHaveBeenCalledWith('cutoff', { type: 'movies', q: 'ron', sort: 'quality', desc: true, page: 1, pageSize: 60 });
    expect(titles()).toEqual(['Ronin', 'Tron']);
    type(el, 'input[type="search"]', 'zzz');
    await settle(fixture);
    expect(text(el)).toContain('No movies match “zzz”.');
  });

  it('searches for the selected episodes, or for all after asking', async () => {
    const { api, el, fixture, click } = await render({ type: 'episodes' });
    el.querySelector<HTMLInputElement>('[aria-label="Select all"]')!.click();
    await settle(fixture);
    expect(text(el, '[role="toolbar"]')).toContain('2 selected');
    el.querySelector<HTMLButtonElement>('[role="toolbar"] .btn-primary')!.click();
    await settle(fixture);
    expect(api.searchWanted).toHaveBeenLastCalledWith('missing', 'episodes', [1, 2], undefined);
    expect(el.querySelector('[role="toolbar"]')).toBeNull();

    const confirm = vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValue(false);
    await click('Search & download all');
    expect(confirm.mock.calls[0][0]).toContain('2 episodes');
    expect(api.searchWanted).toHaveBeenCalledTimes(1);
    confirm.mockResolvedValue(true);
    await click('Search & download all');
    expect(api.searchWanted).toHaveBeenLastCalledWith('missing', 'episodes', null, undefined);
  });

  it('refreshes the counts when a search ends', async () => {
    const { api, fixture } = await render();
    TestBed.inject(Events).commandUpdated.next({ id: 'c', name: 'Search', status: 'Completed', queued: '' } as CommandInfo);
    await settle(fixture);
    expect(api.wantedCounts).toHaveBeenCalledTimes(2);
  });
});
