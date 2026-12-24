import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { MockApi, button, mockApi, settle, setupTest, text } from '../../../testing/test-setup';
import { TitleReviews } from './title-reviews';

const review = (n: number, extra = {}) => ({ author: `Author ${n}`, content: `Review ${n}`, url: `https://www.themoviedb.org/review/${n}`, ...extra });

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
  it('shows author, score, date, text and a link to TMDB', async () => {
    const api = mockApi({ movieReviews: async () => [review(1, { rating: 9, createdAt: '2024-03-05T12:00:00Z', content: '<b>Raw</b>' })] });
    const { el } = await render(api, 'movie');
    expect(api.movieReviews).toHaveBeenCalledWith(5);
    expect(text(el)).toContain('Author 1');
    expect(text(el)).toContain('9/10');
    expect(text(el)).toContain('Mar 5, 2024');
    expect(text(el)).toContain('<b>Raw</b>');
    expect(el.querySelector('a[href="https://www.themoviedb.org/review/1"]')).not.toBeNull();
  });

  it('shows three reviews until asked for all', async () => {
    const { fixture, el } = await render(mockApi({ seriesReviews: async () => [1, 2, 3, 4, 5].map(n => review(n)) }), 'series');
    expect(el.querySelectorAll('[data-review]')).toHaveLength(3);
    button(el, 'Show all 5 reviews').click();
    await settle(fixture);
    expect(el.querySelectorAll('[data-review]')).toHaveLength(5);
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
