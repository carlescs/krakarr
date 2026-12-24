import { TestBed } from '@angular/core/testing';
import { Router } from '@angular/router';
import { describe, expect, it, vi } from 'vitest';
import { MockApi, button, mockApi, settle, setupTest, text, type } from '../../../testing/test-setup';
import { LIVE_SEARCH_DEBOUNCE_MS, UnifiedSearchPage } from './unified-search';

const lookups = (overrides: Record<string, (...args: never[]) => unknown> = {}) => mockApi({
  lookupMovies: async () => [
    { tmdbId: 603, title: 'The Matrix', year: 1999, originalTitle: 'Matrix', runtime: 136 },
    { tmdbId: 604, title: 'The Matrix Reloaded', year: 2003, runtime: 138, movieId: 9 },
  ],
  lookupSeries: async () => [{ tmdbId: 1396, title: 'Breaking Bad', year: 2008, network: 'AMC', status: 'Ended' }],
  lookupPeople: async () => [{ tmdbId: 6384, name: 'Keanu Reeves', knownForDepartment: 'Acting', knownFor: ['The Matrix', 'John Wick'] }],
  lookupKeywords: async () => [{ id: 4379, name: 'time travel' }],
  movies: async () => ({ items: [], page: 1, pageSize: 12, total: 0, libraryTotal: 0 }),
  seriesList: async () => ({ items: [], page: 1, pageSize: 12, total: 0, libraryTotal: 0 }),
  ...overrides,
});

async function create(api: MockApi, inputs: { q?: string; type?: string } = {}, role: 'Admin' | 'User' = 'Admin', debounceMs = 400) {
  setupTest({ api, role, providers: [{ provide: LIVE_SEARCH_DEBOUNCE_MS, useValue: debounceMs }] });
  const fixture = TestBed.createComponent(UnifiedSearchPage);
  if (inputs.q !== undefined) fixture.componentRef.setInput('q', inputs.q);
  if (inputs.type !== undefined) fixture.componentRef.setInput('type', inputs.type);
  const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
  await settle(fixture);
  const el = fixture.nativeElement as HTMLElement;
  const search = async (term: string) => {
    type(el, 'input[name="term"]', term);
    await settle(fixture);
    button(el, 'Search').click();
    await settle(fixture);
  };
  const tab = async (label: string) => {
    ([...el.querySelectorAll('[role="tab"]')] as HTMLElement[]).find(t => t.textContent!.trim().startsWith(label))!.click();
    await settle(fixture);
  };
  return { fixture, el, navigate, search, tab };
}

describe('UnifiedSearchPage', () => {
  it('looks up movies, series, people and keywords at once and previews them all', async () => {
    const api = lookups();
    const { el, navigate, search } = await create(api);
    expect(text(el)).toContain('Search your library, or TMDB for something to add');

    await search(' matrix ');
    for (const lookup of [api.lookupMovies, api.lookupSeries, api.lookupPeople, api.lookupKeywords]) expect(lookup).toHaveBeenCalledWith('matrix');
    expect(navigate).toHaveBeenCalledWith([], expect.objectContaining({ queryParams: { q: 'matrix', type: null } }));
    expect([...el.querySelectorAll('[role="tab"]')].map(t => text(t as HTMLElement))).toEqual(['All', 'Movies 2', 'Series 1', 'People 1', 'Keywords 1']);
    expect([...el.querySelectorAll('kr-media-row h2')].map(h => h.textContent)).toEqual(['Movies', 'Series']);
    expect(el.querySelectorAll('kr-media-card')).toHaveLength(3);
    expect(el.querySelector('a[href="/people/6384"]')?.textContent).toContain('Keanu Reeves');
    expect(el.querySelector('a[href="/keywords?keywords=4379"]')?.textContent).toContain('time travel');
  });

  it('shows what the library already has first, even when TMDB cannot be asked', async () => {
    const fail = async () => { throw new Error('TMDB is not configured'); };
    const api = lookups({
      lookupMovies: fail, lookupSeries: fail, lookupPeople: fail, lookupKeywords: fail,
      movies: async () => ({ items: [
        { id: 8, title: 'Animatrix', year: 2003, monitored: true, hasFile: false, isAvailable: true },
        { id: 9, title: 'The Matrix', year: 1999, monitored: true, hasFile: true, quality: 'Bluray-1080p' },
      ], page: 1, pageSize: 12, total: 2, libraryTotal: 90 }),
      seriesList: async () => ({ items: [{ id: 4, title: 'Matrix Stories', year: 2020, episodeCount: 10, episodeFileCount: 8 }], page: 1, pageSize: 12, total: 1, libraryTotal: 30 }),
    });
    const { el, search } = await create(api);
    await search('matrix');
    expect(api.movies).toHaveBeenCalledWith({ q: 'matrix', pageSize: 12 });
    // Titles that begin with the term come first, articles aside.
    const hits = [...el.querySelectorAll<HTMLAnchorElement>('[data-section="library"] a')];
    expect(hits.map(a => a.getAttribute('href'))).toEqual(['/movies/9', '/series/4', '/movies/8']);
    expect(text(hits[0])).toContain('Bluray-1080p');
    expect(text(hits[1])).toContain('8 of 10 episodes');
    expect(text(hits[2])).toContain('Missing');
  });

  it('goes back to the search box with the find shortcut', async () => {
    const { fixture, el } = await create(lookups(), { q: 'matrix' });
    document.body.append(fixture.nativeElement);
    const input = el.querySelector<HTMLInputElement>('input[name="term"]')!;
    expect(document.activeElement).not.toBe(input);
    document.body.dispatchEvent(new KeyboardEvent('keydown', { key: '/', bubbles: true, cancelable: true }));
    expect(document.activeElement).toBe(input);
    expect([input.selectionStart, input.selectionEnd]).toEqual([0, 6]);
    fixture.nativeElement.remove();
  });

  it('lists movies in full with add buttons, and marks titles in the library', async () => {
    const { fixture, el, navigate, search, tab } = await create(lookups());
    await search('matrix');
    await tab('Movies');
    expect(navigate).toHaveBeenLastCalledWith([], expect.objectContaining({ queryParams: { q: 'matrix', type: 'movies' } }));
    expect(el.querySelectorAll('[data-testid="title-result"]')).toHaveLength(2);
    expect(text(el, '[data-testid="title-result"] .text-xs')).toBe('Matrix'); // original title
    expect(el.querySelector('a.btn-secondary[href="/movies/9"]')?.textContent).toContain('In library');

    button(el, 'Add').click();
    await settle(fixture);
    expect(el.querySelector('kr-add-movie-modal')).not.toBeNull();
  });

  it('opens the series add dialog from the series tab', async () => {
    const { fixture, el, search, tab } = await create(lookups());
    await search('breaking');
    await tab('Series');
    expect(text(el)).toContain('AMC · Ended');
    button(el, 'Add').click();
    await settle(fixture);
    expect(el.querySelector('kr-add-series-modal')).not.toBeNull();
  });

  it('lets plain users request titles instead', async () => {
    const api = lookups({ createRequest: async () => ({ id: 1, tmdbId: 603, title: 'The Matrix' }) });
    const { fixture, el, search, tab } = await create(api, {}, 'User');
    expect(text(el)).toContain('something to request');
    await search('matrix');
    await tab('Movies');
    button(el, 'Request').click();
    await settle(fixture);
    button(el.querySelector('[role="dialog"]') as HTMLElement, 'Request').click();
    await settle(fixture);
    expect(api.createRequest).toHaveBeenCalledWith('Movie', 603);
    expect(el.querySelector('a[href="/requests"]')?.textContent).toContain('Requested');
  });

  it('focuses the search box when opened without a search', async () => {
    const focus = vi.spyOn(HTMLInputElement.prototype, 'focus');
    await create(lookups());
    expect(focus).toHaveBeenCalled();
    focus.mockRestore();
  });

  it('leaves focus alone when the URL carries a search', async () => {
    const focus = vi.spyOn(HTMLInputElement.prototype, 'focus');
    await create(lookups(), { q: 'matrix' });
    expect(focus).not.toHaveBeenCalled();
    focus.mockRestore();
  });

  it('restores the search and tab from the URL', async () => {
    const api = lookups();
    const { el } = await create(api, { q: 'keanu', type: 'people' });
    expect(api.lookupPeople).toHaveBeenCalledWith('keanu');
    expect((el.querySelector('input[name="term"]') as HTMLInputElement).value).toBe('keanu');
    expect(el.querySelector('a[href="/people/6384"]')?.textContent).toContain('Known for: The Matrix, John Wick');
    expect(el.querySelector('[role="tab"][aria-selected="true"]')?.textContent).toContain('People');
  });

  it('shows a failed lookup next to the ones that worked', async () => {
    const { el, search, tab } = await create(lookups({ lookupSeries: async () => { throw new Error('TheTVDB API key is not configured'); } }));
    await search('matrix');
    expect(text(el)).toContain('TheTVDB API key is not configured — see Settings → Metadata');
    expect(text(el)).toContain('The Matrix');
    await tab('Series');
    expect(text(el, '.card')).toContain('TheTVDB API key is not configured');
  });

  it('says when nothing was found', async () => {
    const empty = async () => [];
    const { el, search, tab } = await create(lookups({ lookupMovies: empty, lookupSeries: empty, lookupPeople: empty, lookupKeywords: empty }));
    await search('zzz');
    expect(text(el)).toContain('Nothing found for “zzz”.');
    await tab('Movies');
    expect(text(el)).toContain('No movies found.');
  });

  it('searches as you type once you pause, replacing the history entry', async () => {
    const api = lookups();
    const { fixture, el, navigate } = await create(api, {}, 'Admin', 20);
    const typeAndWait = async (value: string, ms: number) => {
      type(el, 'input[name="term"]', value);
      await new Promise(resolve => setTimeout(resolve, ms));
      await settle(fixture);
    };

    await typeAndWait('m', 40); // too short to search by itself
    await typeAndWait('ma', 0);
    await typeAndWait('mat', 40);
    expect(api.lookupMovies).toHaveBeenCalledTimes(1);
    expect(api.lookupMovies).toHaveBeenCalledWith('mat');
    expect(navigate).toHaveBeenLastCalledWith([], expect.objectContaining({ queryParams: { q: 'mat', type: null }, replaceUrl: true }));
    expect(el.querySelectorAll('kr-media-card')).toHaveLength(3);

    await typeAndWait('', 0); // clearing goes back to the start
    expect(text(el)).toContain('Search your library, or TMDB for something to add');
    expect(navigate).toHaveBeenLastCalledWith([], expect.objectContaining({ queryParams: { q: null, type: null }, replaceUrl: true }));
  });

  it('keeps the previous results, dimmed, until the new ones arrive', async () => {
    let answer!: (items: unknown[]) => void;
    const api = lookups();
    const { fixture, el, search, tab } = await create(api);
    await search('matrix');
    await tab('Movies');
    api.lookupMovies.mockImplementation(() => new Promise(resolve => { answer = resolve as (items: unknown[]) => void; }));

    await search('heat');
    const list = el.querySelector('[data-testid="title-result"]')!.parentElement!;
    expect(el.querySelectorAll('[data-testid="title-result"]')).toHaveLength(2);
    expect(list.classList).toContain('kr-results-pending');

    answer([{ tmdbId: 949, title: 'Heat', year: 1995 }]);
    await settle(fixture);
    expect(list.classList).not.toContain('kr-results-pending');
    expect([...el.querySelectorAll('[data-testid="title-result"] h2')].map(h => text(h as HTMLElement))).toEqual(['Heat']);
  });
});
