import { Api } from './api';
import { TitleReview } from './models';

export type ReviewKind = 'movie' | 'series';
/** Whether a title's id is its library id or its TMDB id. */
export type ReviewSource = 'library' | 'tmdb';

/** The page of a title: its library page, or its preview when it isn't in the library. */
export function titlePath(kind: ReviewKind, id: number, source: ReviewSource): string {
  const base = kind === 'movie' ? '/movies' : '/series';
  return source === 'tmdb' ? `${base}/tmdb/${id}` : `${base}/${id}`;
}

/** The page with all the reviews of a title. */
export function reviewsPath(kind: ReviewKind, id: number, source: ReviewSource): string {
  return titlePath(kind, id, source) + '/reviews';
}

/** Element id (and URL fragment) of a review on the reviews page, from its TMDB address. */
export function reviewAnchor(review: TitleReview): string {
  return 'review-' + review.url.slice(review.url.lastIndexOf('/') + 1);
}

export function loadReviews(api: Api, kind: ReviewKind, id: number, source: ReviewSource): Promise<TitleReview[]> {
  if (source === 'tmdb') return kind === 'movie' ? api.tmdbMovieReviews(id) : api.tmdbSeriesReviews(id);
  return kind === 'movie' ? api.movieReviews(id) : api.seriesReviews(id);
}
