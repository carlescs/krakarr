import { expect, it } from 'vitest';
import { reviewAnchor, reviewsPath } from './reviews';

it('builds the address of the reviews page and of one review on it', () => {
  expect(reviewsPath('movie', 5, 'library')).toBe('/movies/5/reviews');
  expect(reviewsPath('series', 1396, 'tmdb')).toBe('/series/tmdb/1396/reviews');
  expect(reviewAnchor({ author: 'Ana', content: '', url: 'https://www.themoviedb.org/review/aa1' })).toBe('review-aa1');
});
