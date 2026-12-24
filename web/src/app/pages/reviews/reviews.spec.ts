import { TestBed } from '@angular/core/testing';
import { ActivatedRoute } from '@angular/router';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { MockApi, mockApi, settle, setupTest, text } from '../../../testing/test-setup';
import { ReviewsPage } from './reviews';

const review = (n: number) => ({ author: `Author ${n}`, content: `Review ${n}`, url: `https://www.themoviedb.org/review/${n}` });
const proto = Element.prototype as { scrollIntoView?: () => void };
const original = proto.scrollIntoView;

async function render(api: MockApi, inputs: Record<string, unknown>, fragment: string | null = null) {
  setupTest({ api, providers: [{ provide: ActivatedRoute, useValue: { snapshot: { fragment } } }] });
  const fixture = TestBed.createComponent(ReviewsPage);
  for (const [name, value] of Object.entries(inputs)) fixture.componentRef.setInput(name, value);
  await settle(fixture);
  return fixture.nativeElement as HTMLElement;
}

describe('ReviewsPage', () => {
  afterEach(() => { proto.scrollIntoView = original; });

  it('lists every review of a library title and links back to it', async () => {
    const api = mockApi({ movieReviews: async () => [1, 2, 3, 4, 5].map(review), movie: async () => ({ id: 5, title: 'Arrival', year: 2016, libraryId: 1 }) });
    const el = await render(api, { kind: 'movie', id: '5' });
    expect(api.movieReviews).toHaveBeenCalledWith(5);
    expect(el.querySelectorAll('[data-review]')).toHaveLength(5);
    expect(text(el, 'h1')).toBe('Reviews of Arrival (2016)');
    expect(text(el)).toContain('5 reviews from TMDB');
    expect(text(el, 'kr-back-link a')).toBe('Arrival');
    expect(el.querySelector('kr-back-link a')!.getAttribute('href')).toBe('/movies/5');
  });

  it('scrolls to the review named in the address', async () => {
    const scrolled: string[] = [];
    proto.scrollIntoView = vi.fn(function (this: Element) { scrolled.push(this.id); });
    const api = mockApi({
      tmdbSeriesReviews: async () => [review(1), review(2)], tmdbSeries: async () => ({ show: { title: 'Dark', year: 2017 } }),
    });
    const el = await render(api, { kind: 'series', source: 'tmdb', id: '70523' }, 'review-2');
    expect(scrolled).toEqual(['review-2']);
    expect(el.querySelector('kr-back-link a')!.getAttribute('href')).toBe('/series/tmdb/70523');
  });

  it('says when there are no reviews, and reports errors', async () => {
    expect(text(await render(mockApi({ movieReviews: async () => [] }), { id: '5' }))).toContain('Nobody has reviewed');
    TestBed.resetTestingModule();
    const failing = mockApi({ movieReviews: async () => { throw new Error('TMDB API key is not configured'); } });
    expect(text(await render(failing, { id: '5' }))).toContain('TMDB API key is not configured');
  });
});
