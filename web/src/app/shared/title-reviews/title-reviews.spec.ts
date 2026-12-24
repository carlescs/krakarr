import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { MockApi, mockApi, settle, setupTest, text } from '../../../testing/test-setup';
import { TitleReviews } from './title-reviews';

const review = (n: number) => ({ author: `Author ${n}`, content: `Review ${n}`, url: `https://www.themoviedb.org/review/${n}` });

async function render(api: MockApi, kind: 'movie' | 'series', source: 'library' | 'tmdb' = 'library') {
  setupTest({ api });
  const fixture = TestBed.createComponent(TitleReviews);
  fixture.componentRef.setInput('kind', kind);
  fixture.componentRef.setInput('id', 5);
  fixture.componentRef.setInput('source', source);
  await settle(fixture);
  return { fixture, el: fixture.nativeElement as HTMLElement };
}

describe('TitleReviews', () => {
  it('shows three reviews and links to the page with all of them', async () => {
    const { el } = await render(mockApi({ seriesReviews: async () => [1, 2, 3, 4, 5].map(n => review(n)) }), 'series');
    expect(el.querySelectorAll('[data-review]')).toHaveLength(3);
    const all = el.querySelector('a[href="/series/5/reviews"]')!;
    expect(text(all as HTMLElement)).toBe('Show all 5 reviews');
  });

  it('opens a long review on the reviews page', async () => {
    const height = vi.spyOn(Element.prototype, 'scrollHeight', 'get').mockReturnValue(200);
    try {
      const { el } = await render(mockApi({ movieReviews: async () => [review(1)] }), 'movie');
      expect(text(el, 'a[href="/movies/5/reviews#review-1"]')).toBe('Show more');
      expect(text(el)).not.toContain('Show all');
    } finally { height.mockRestore(); }
  });

  it('uses the TMDB endpoints for titles outside the library', async () => {
    const api = mockApi({ tmdbSeriesReviews: async () => [review(1)] });
    const { el } = await render(api, 'series', 'tmdb');
    expect(api.tmdbSeriesReviews).toHaveBeenCalledWith(5);
    expect(text(el)).toContain('Review 1');
  });

  it('renders nothing without reviews or without a TMDB key', async () => {
    expect(text((await render(mockApi({ movieReviews: async () => [] }), 'movie')).el)).toBe('');
    TestBed.resetTestingModule();
    const noKey = mockApi({ movieReviews: async () => { throw new Error('TMDB API key is not configured'); } });
    expect(text((await render(noKey, 'movie')).el)).toBe('');
  });

  it('reports other errors', async () => {
    const { el } = await render(mockApi({ movieReviews: async () => { throw new Error('Cannot reach TMDB'); } }), 'movie');
    expect(text(el)).toContain('Cannot reach TMDB');
  });
});
