import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { libraryIconPath } from '../../../core/libraries';
import { Library, RootFolder } from '../../../core/models';
import { button, mockApi, settle, setupTest, text, type } from '../../../../testing/test-setup';
import { LibrarySettings } from './libraries';

const library = (id: number, name: string, mediaType: 'Movie' | 'Series', extra: Partial<Library> = {}): Library => ({
  id, name, mediaType, icon: mediaType === 'Movie' ? 'film' : 'tv', sortOrder: id, anime: false, defaultQualityProfileId: null, defaultMonitor: 'All',
  builtIn: id <= 2, itemCount: 0, rootFolderIds: [], ...extra,
});
const movies = library(1, 'Movies', 'Movie', { itemCount: 12 });
const series = library(2, 'Series', 'Series', { itemCount: 3 });
const anime = library(3, 'Anime', 'Series', { icon: 'torii', anime: true });
const folders: RootFolder[] = [
  { id: 1, path: '/data/movies', mediaType: 'Movie', libraryId: 1, accessible: true, freeSpace: 1024 },
  { id: 2, path: '/data/tv', mediaType: 'Series', libraryId: 2, accessible: false },
];

function cards(el: HTMLElement) {
  return [...el.querySelectorAll<HTMLElement>('li[aria-label]')];
}

describe('LibrarySettings', () => {
  it('lists the libraries with their icon, type and root folders', async () => {
    setupTest({ api: mockApi({ libraries: async () => [movies, series, anime], rootFolders: async () => folders, qualityProfiles: async () => [] }) });
    const fixture = TestBed.createComponent(LibrarySettings);
    await settle(fixture);
    const [m, s, a] = cards(fixture.nativeElement);
    expect(text(m)).toContain('12 movies');
    expect(text(m)).toContain('/data/movies');
    expect(text(s)).toContain('Not accessible');
    expect([...a.querySelectorAll('.badge')].map(b => text(b as HTMLElement))).toEqual(['Series', 'Anime']);
    expect(text(a)).toContain('No root folder yet');
    expect(a.querySelector('svg path')?.getAttribute('d')).toBe(libraryIconPath('torii'));
    // Built-in libraries can't be deleted; others can once empty.
    expect(text(m)).not.toContain('Delete');
    expect(text(a)).toContain('Delete');
  });

  it('adds an anime library from the preset with its first root folder', async () => {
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
    expect(el.querySelector('[role="radio"][aria-checked="true"]')?.getAttribute('aria-label')).toBe('Torii (anime)');

    type(el, '#library-folder', '/data/anime');
    type(el, '#library-profile', '2: 5');
    type(el, '#library-monitor', 'Future');
    await settle(fixture);
    button(el, 'Add library').click();
    await settle(fixture);
    expect(api.addLibrary).toHaveBeenCalledWith({
      name: 'Anime', mediaType: 'Series', icon: 'torii', anime: true, defaultQualityProfileId: 5, defaultMonitor: 'Future',
    });
    expect(api.addRootFolder).toHaveBeenCalledWith('/data/anime', 'Series', 7);
    expect(el.querySelector('#library-name')).toBeNull();
    expect(api.libraries).toHaveBeenCalledTimes(3); // first load, then the tab and the navigation reload
  });

  it('edits a library with another icon; its type stays', async () => {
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
    expect(text(el)).toContain("Series (can't be changed)");
    type(el, '#library-name', 'TV shows');
    button(el, 'Star').click();
    await settle(fixture);
    button(el, 'Save').click();
    await settle(fixture);
    expect(api.updateLibrary).toHaveBeenCalledWith(2, {
      name: 'TV shows', mediaType: 'Series', icon: 'star', anime: false, defaultQualityProfileId: null, defaultMonitor: 'All',
    });
  });

  it('reorders, deletes libraries and removes root folders', async () => {
    vi.spyOn(window, 'confirm').mockReturnValue(true);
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
});
