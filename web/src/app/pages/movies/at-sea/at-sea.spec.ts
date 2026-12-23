import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { Events } from '../../../core/events';
import { MovieListItem, MovieListQuery, TorrentStatus } from '../../../core/models';
import { mockApi, settle, setupTest, text } from '../../../../testing/test-setup';
import { AT_SEA_MAX, AtSea } from './at-sea';

const movie = (id: number, o: Partial<MovieListItem> = {}) => ({ id, title: `Movie ${id}`, year: 1920, monitored: true, hasFile: false, ...o }) as MovieListItem;

async function render(downloading: MovieListItem[], missing: MovieListItem[]) {
  const api = setupTest({
    api: mockApi({
      movies: async (q: MovieListQuery = {}) => {
        const items = q.filter === 'downloading' ? downloading : missing;
        return { items, page: 1, pageSize: 12, total: items.length, libraryTotal: 50 };
      },
    }),
  });
  const fixture = TestBed.createComponent(AtSea);
  fixture.componentRef.setInput('library', 4);
  await settle(fixture);
  return { api, fixture, el: fixture.nativeElement as HTMLElement };
}

const links = (el: HTMLElement) => [...el.querySelectorAll('a')].map(a => a.getAttribute('href'));

describe('AtSea', () => {
  it('lists downloading movies before missing ones, each once, without upgrades', async () => {
    const { api, fixture, el } = await render([movie(1, { downloadProgress: 23 }), movie(9, { hasFile: true, downloadProgress: 5 })], [movie(1), movie(2)]);
    expect(api.movies).toHaveBeenCalledWith(expect.objectContaining({ library: 4, filter: 'missing' }));
    expect(links(el)).toEqual(['/movies/1', '/movies/2']);
    expect(text(el)).toContain('23% downloaded');
    expect(text(el)).toContain('Looking for a release');

    TestBed.inject(Events).downloads.set([{ movieId: 1, state: 'Downloading', progress: 64, etaSeconds: 300, imported: false } as TorrentStatus]);
    await settle(fixture);
    expect(text(el)).toContain('64% downloaded');
    expect(text(el)).toContain('5m 0s left');
  });

  it('offers the whole list when there are more missing than fit', async () => {
    const { fixture, el } = await render([], Array.from({ length: AT_SEA_MAX + 3 }, (_, i) => movie(i + 1)));
    const shown = vi.fn();
    fixture.componentInstance.showMissing.subscribe(shown);
    expect(links(el)).toHaveLength(AT_SEA_MAX);
    const all = el.querySelector('button')!;
    expect(all.textContent).toContain(`All ${AT_SEA_MAX + 3} missing`);
    all.click();
    expect(shown).toHaveBeenCalled();
  });

  it('takes no room when everything has arrived', async () => {
    const { el } = await render([], []);
    expect(el.querySelector('section')).toBeNull();
  });
});
