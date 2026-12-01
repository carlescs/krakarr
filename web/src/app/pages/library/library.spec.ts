import { TestBed } from '@angular/core/testing';
import { Title } from '@angular/platform-browser';
import { describe, expect, it } from 'vitest';
import { Libraries } from '../../core/libraries';
import { Library } from '../../core/models';
import { mockApi, settle, setupTest, text } from '../../../testing/test-setup';
import { LibraryPage } from './library';

const library = (id: number, name: string, mediaType: 'Movie' | 'Series'): Library => ({
  id, name, mediaType, icon: 'tv', sortOrder: id, defaultNumbering: 'Standard', searchCategories: [], defaultQualityProfileId: null, defaultMonitor: 'All', itemCount: 0, rootFolderIds: [],
});
const LIBRARIES = [library(1, 'Movies', 'Movie'), library(2, 'Series', 'Series'), library(3, 'Anime', 'Series')];
const emptyPage = { items: [], page: 1, pageSize: 60, total: 0, libraryTotal: 0 };

describe('LibraryPage', () => {
  it('lists the series of a series library under its name', async () => {
    const api = setupTest({
      api: mockApi({ libraries: async () => LIBRARIES, seriesList: async () => emptyPage, subscriptions: async () => ({ movieIds: [], seriesIds: [] }) }),
    });
    const fixture = TestBed.createComponent(LibraryPage);
    fixture.componentRef.setInput('libraryId', '3');
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('kr-series-list')).not.toBeNull();
    expect(text(el, 'h1')).toContain('Anime');
    expect(api.seriesList).toHaveBeenCalledWith(expect.objectContaining({ library: 3 }));
    expect(TestBed.inject(Title).getTitle()).toBe('Anime · Krakarr');
    // Adding a series now preselects this library.
    expect(TestBed.inject(Libraries).preferred('Series')?.id).toBe(3);
  });

  it('lists the movies of a movie library', async () => {
    const api = setupTest({
      api: mockApi({ libraries: async () => LIBRARIES, movies: async () => emptyPage, movieCollections: async () => [], subscriptions: async () => ({ movieIds: [], seriesIds: [] }) }),
    });
    const fixture = TestBed.createComponent(LibraryPage);
    fixture.componentRef.setInput('libraryId', '1');
    await settle(fixture);
    expect((fixture.nativeElement as HTMLElement).querySelector('kr-movie-list')).not.toBeNull();
    expect(api.movies).toHaveBeenCalledWith(expect.objectContaining({ library: 1 }));
  });

  it('says when the library does not exist', async () => {
    setupTest({ api: mockApi({ libraries: async () => LIBRARIES }) });
    const fixture = TestBed.createComponent(LibraryPage);
    fixture.componentRef.setInput('libraryId', '42');
    await settle(fixture);
    expect(text(fixture.nativeElement, 'h1')).toBe('Library not found');
  });
});
