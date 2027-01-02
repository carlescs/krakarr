import { Dialogs } from '../../../core/dialogs';
import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { libraryIconPath } from '../../../core/libraries';
import { RootFolder } from '../../../core/models';
import { button, mockApi, settle, setupTest, text, type, testLibrary } from '../../../../testing/test-setup';
import { LibrarySettings } from './libraries';

const movies = testLibrary(1, 'Movies', 'Movie', { itemCount: 12 });
const series = testLibrary(2, 'Series', 'Series', { itemCount: 3 });
const anime = testLibrary(3, 'Anime', 'Series', { icon: 'torii', defaultNumbering: 'Absolute', searchCategories: [5070] });
const folders: RootFolder[] = [
  { id: 1, path: '/data/movies', mediaType: 'Movie', libraryId: 1, accessible: true, freeSpace: 1024 },
  { id: 2, path: '/data/tv', mediaType: 'Series', libraryId: 2, accessible: false },
];

function cards(el: HTMLElement) {
  return [...el.querySelectorAll<HTMLElement>('li[aria-label]')];
}

describe('LibrarySettings', () => {
  afterEach(() => vi.restoreAllMocks());

  it('lists the libraries with their icon, type and root folders', async () => {
    setupTest({ api: mockApi({ libraries: async () => [movies, series, anime], rootFolders: async () => folders, qualityProfiles: async () => [] }) });
    const fixture = TestBed.createComponent(LibrarySettings);
    await settle(fixture);
    const [m, s, a] = cards(fixture.nativeElement);
    expect(text(m)).toContain('12 movies');
    expect(text(m)).toContain('/data/movies');
    expect(text(s)).toContain('Not accessible');
    expect([...a.querySelectorAll('.badge')].map(b => text(b as HTMLElement))).toEqual(['Series', 'Absolute', '+ 5070']);
    expect(text(a)).toContain('No root folder yet');
    expect(a.querySelector('svg path')?.getAttribute('d')).toBe(libraryIconPath('torii'));
    // Any library can be deleted once empty.
    expect(button(m, 'Delete').disabled).toBe(true);
    expect(button(a, 'Delete').disabled).toBe(false);
  });

  it('adds an anime library from the preset: plain settings, with its first root folder', async () => {
    const created = { ...anime, id: 7 };
    const api = setupTest({
      api: mockApi({
        libraries: async () => [movies, series],
        rootFolders: async () => folders,
        qualityProfiles: async () => [{ id: 4, name: 'Any' }, { id: 5, name: 'Anime 1080p' }],
        addLibrary: async () => created,
        addRootFolder: async () => ({ id: 3, path: '/data/anime', mediaType: 'Series', libraryId: 7, accessible: true }),
      }),
    });
    const fixture = TestBed.createComponent(LibrarySettings);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    button(el, 'Anime').click();
    await settle(fixture);
    expect((el.querySelector('#library-name') as HTMLInputElement).value).toBe('Anime');
    expect(el.querySelector('[role="radio"][aria-checked="true"]')?.getAttribute('aria-label')).toBe('Torii');
    expect((el.querySelector('#library-numbering') as HTMLSelectElement).value).toBe('Absolute');
    expect((el.querySelector('#library-categories') as HTMLInputElement).value).toBe('5070');

    type(el, '#library-folder', '/data/anime');
    type(el, '#library-categories', '5070, 5080 x');
    type(el, '#library-profile', '2: 5');
    type(el, '#library-monitor', 'Future');
    await settle(fixture);
    button(el, 'Add library').click();
    await settle(fixture);
    expect(api.addLibrary).toHaveBeenCalledWith({
      name: 'Anime', mediaType: 'Series', icon: 'torii', defaultNumbering: 'Absolute', searchCategories: [5070, 5080], defaultQualityProfileId: 5,
      defaultMonitor: 'Future',
    });
    expect(api.addRootFolder).toHaveBeenCalledWith('/data/anime', 'Series', 7);
    expect(el.querySelector('#library-name')).toBeNull();
    expect(api.libraries).toHaveBeenCalledTimes(3); // first load, then the tab and the navigation reload
  });

  it('reconfigures any library, and changes its type only while empty', async () => {
    const api = setupTest({
      api: mockApi({
        libraries: async () => [movies, series],
        rootFolders: async () => folders,
        qualityProfiles: async () => [],
        updateLibrary: async () => series,
      }),
    });
    const fixture = TestBed.createComponent(LibrarySettings);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    button(cards(el)[1], 'Edit').click();
    await settle(fixture);
    // Series holds titles: its type is locked.
    expect([...el.querySelectorAll<HTMLInputElement>('input[name="library-type"]')].every(r => r.disabled)).toBe(true);
    type(el, '#library-name', 'TV shows');
    type(el, '#library-numbering', 'Absolute');
    button(el, 'Star').click();
    await settle(fixture);
    button(el, 'Save').click();
    await settle(fixture);
    expect(api.updateLibrary).toHaveBeenCalledWith(2, {
      name: 'TV shows', mediaType: 'Series', icon: 'star', defaultNumbering: 'Absolute', searchCategories: [], defaultQualityProfileId: null,
      defaultMonitor: 'All',
    });
  });

  it('marks libraries of daily shows', async () => {
    setupTest({ api: mockApi({ libraries: async () => [testLibrary(4, 'Talk shows', 'Series', { defaultNumbering: 'Daily' })], rootFolders: async () => [], qualityProfiles: async () => [] }) });
    const fixture = TestBed.createComponent(LibrarySettings);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    expect(text(cards(el)[0])).toContain('Daily');
    button(cards(el)[0], 'Edit').click();
    await settle(fixture);
    expect((el.querySelector('#library-numbering') as HTMLSelectElement).value).toBe('Daily');
  });

  it('reorders, deletes libraries and removes root folders', async () => {
    vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValue(true);
    const api = setupTest({
      api: mockApi({
        libraries: async () => [movies, series, anime],
        rootFolders: async () => folders,
        qualityProfiles: async () => [],
        reorderLibraries: async () => [anime, movies, series],
        deleteLibrary: async () => undefined,
        deleteRootFolder: async () => undefined,
      }),
    });
    const fixture = TestBed.createComponent(LibrarySettings);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    button(el, 'Move Anime up').click();
    await settle(fixture);
    expect(api.reorderLibraries).toHaveBeenCalledWith([1, 3, 2]);
    expect(cards(el).map(c => c.getAttribute('aria-label'))).toEqual(['Anime', 'Movies', 'Series']);

    button(cards(el)[0], 'Delete').click();
    await settle(fixture);
    expect(api.deleteLibrary).toHaveBeenCalledWith(3);

    button(cards(el).find(c => c.getAttribute('aria-label') === 'Series')!, 'Remove').click();
    await settle(fixture);
    expect(api.deleteRootFolder).toHaveBeenCalledWith(2);
  });

  it('turns an empty movie library into a series one', async () => {
    const api = setupTest({
      api: mockApi({
        libraries: async () => [testLibrary(1, 'Movies', 'Movie')],
        rootFolders: async () => [],
        qualityProfiles: async () => [],
        updateLibrary: async () => testLibrary(1, 'Cartoons', 'Series'),
      }),
    });
    const fixture = TestBed.createComponent(LibrarySettings);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    button(el, 'Edit').click();
    await settle(fixture);
    expect(el.querySelector('#library-numbering')).toBeNull(); // movies have no episodes
    el.querySelectorAll<HTMLInputElement>('input[name="library-type"]')[1].click();
    await settle(fixture);
    type(el, '#library-name', 'Cartoons');
    await settle(fixture);
    button(el, 'Save').click();
    await settle(fixture);
    expect(api.updateLibrary).toHaveBeenCalledWith(1, expect.objectContaining({ name: 'Cartoons', mediaType: 'Series', defaultNumbering: 'Standard' }));
  });
});
