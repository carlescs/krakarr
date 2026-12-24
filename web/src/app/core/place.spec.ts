import { TestBed } from '@angular/core/testing';
import { expect, it } from 'vitest';
import { mockApi, setupTest, testLibrary } from '../../testing/test-setup';
import { Libraries } from './libraries';
import { Place } from './place';

it('Place knows which navigation entry a page belongs to and where it leads back', async () => {
  setupTest({ api: mockApi({ libraries: async () => [testLibrary(1, 'Movies', 'Movie'), testLibrary(2, 'Series', 'Series'), testLibrary(3, 'Kids', 'Movie')] }) });
  await TestBed.inject(Libraries).load();
  const place = TestBed.inject(Place);
  const at = (path: string) => [place.sectionOf(path), place.parentOf(path)];

  expect(at('/movies/5')).toEqual([null, '/movies']); // still loading
  place.setLibrary('/movies/5', 3);
  expect(at('/movies/5')).toEqual(['/library/3', '/library/3']);
  expect(at('/movies/5/reviews')).toEqual(['/library/3', '/movies/5']);
  expect(at('/movies/tmdb/9/reviews')).toEqual(['/discover', '/movies/tmdb/9']);
  expect(at('/movies/6')).toEqual([null, '/movies']);
  expect(at('/movies/tmdb/9')).toEqual(['/discover', '/discover']);
  expect(at('/series/import')).toEqual(['/library/2', '/library/2']);
  expect(at('/movies/collections/4')).toEqual(['/library/1', '/library/1']);
  expect(at('/people/4')).toEqual(['/discover', '/discover']);
  expect(at('/keywords')).toEqual(['/discover', '/discover/search']);
  expect(at('/discover/search')).toEqual([null, '/discover']); // below /discover by its address
  expect(at('/transcoding/jobs/1')).toEqual([null, '/transcoding/history']);
  expect(at('/calendar')).toEqual([null, null]);
});
