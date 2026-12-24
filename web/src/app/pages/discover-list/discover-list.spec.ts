import { CdkVirtualScrollViewport } from '@angular/cdk/scrolling';
import { TestBed } from '@angular/core/testing';
import { By } from '@angular/platform-browser';
import { describe, expect, it } from 'vitest';
import { button, mockApi, settle, setupTest, text } from '../../../testing/test-setup';
import { DiscoverListPage } from './discover-list';

const movie = (tmdbId: number) => ({ tmdbId, title: `Movie ${tmdbId}`, year: 2020, runtime: 0 });

describe('DiscoverListPage', () => {
  it('automatically pages through a short list without duplicates', async () => {
    const api = setupTest({
      api: mockApi({
        discoverMovies: async (_list: string, page: number) => page === 1
          ? { results: [movie(1), movie(2)], page: 1, totalPages: 2 }
          : { results: [movie(2), movie(3)], page: 2, totalPages: 2 },
      }),
    });
    const fixture = TestBed.createComponent(DiscoverListPage);
    fixture.componentRef.setInput('media', 'movies');
    fixture.componentRef.setInput('list', 'popular');
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    expect(api.discoverMovies).toHaveBeenCalledWith('popular', 1);
    expect(api.discoverMovies).toHaveBeenCalledWith('popular', 2);
    expect(text(el, 'h1')).toBe('Popular movies');
    expect(el.querySelectorAll('kr-media-card')).toHaveLength(3);
  });

  it('virtually renders rows and loads the next page when scrolling near the end', async () => {
    const page1 = Array.from({ length: 50 }, (_, i) => movie(i + 1));
    const page2 = Array.from({ length: 10 }, (_, i) => movie(51 + i));
    const api = setupTest({
      api: mockApi({
        discoverMovies: async (_list: string, page: number) => page === 1
          ? { results: page1, page: 1, totalPages: 2 }
          : { results: page2, page: 2, totalPages: 2 },
      }),
    });
    const fixture = TestBed.createComponent(DiscoverListPage);
    fixture.componentRef.setInput('media', 'movies');
    fixture.componentRef.setInput('list', 'popular');
    await settle(fixture);

    const el = fixture.nativeElement as HTMLElement;
    expect(api.discoverMovies).toHaveBeenCalledTimes(1);
    const renderedCount = el.querySelectorAll('kr-media-card').length;
    expect(renderedCount).toBeGreaterThan(0);
    expect(renderedCount).toBeLessThan(50);

    const viewport = fixture.debugElement.query(By.directive(CdkVirtualScrollViewport)).componentInstance as CdkVirtualScrollViewport;
    viewport.setRenderedRange({ start: 5, end: 10 });
    await settle(fixture);

    expect(api.discoverMovies).toHaveBeenCalledTimes(2);
    expect(api.discoverMovies).toHaveBeenCalledWith('popular', 2);
    viewport.setRenderedRange({ start: 7, end: 12 });
    await settle(fixture);
    expect(text(el)).toContain('Movie 60');
  });

  it('restarts when the list changes', async () => {
    const api = setupTest({
      api: mockApi({
        discoverMovies: async () => ({ results: [movie(1)], page: 1, totalPages: 1 }),
        discoverSeries: async () => ({ results: [{ tmdbId: 9, title: 'Dark', year: 2017 }], page: 1, totalPages: 1 }),
      }),
    });
    const fixture = TestBed.createComponent(DiscoverListPage);
    fixture.componentRef.setInput('media', 'movies');
    fixture.componentRef.setInput('list', 'trending');
    await settle(fixture);
    fixture.componentRef.setInput('media', 'series');
    await settle(fixture);
    expect(api.discoverSeries).toHaveBeenCalledWith('trending', 1);
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelectorAll('kr-media-card')).toHaveLength(1);
    expect(text(el)).toContain('Dark');
  });

  it('shows errors and allows retrying failed pages', async () => {
    let failPage2 = true;
    const api = setupTest({
      api: mockApi({
        discoverMovies: async (_list: string, page: number) => {
          if (page === 2 && failPage2) throw new Error('TMDB rate limit');
          return page === 1
            ? { results: [movie(1), movie(2)], page: 1, totalPages: 2 }
            : { results: [movie(3)], page: 2, totalPages: 2 };
        },
      }),
    });
    const fixture = TestBed.createComponent(DiscoverListPage);
    fixture.componentRef.setInput('media', 'movies');
    fixture.componentRef.setInput('list', 'trending');
    await settle(fixture);

    const el = fixture.nativeElement as HTMLElement;
    expect(api.discoverMovies).toHaveBeenCalledTimes(2);
    expect(text(el)).toContain('TMDB rate limit — see Settings → Metadata');

    failPage2 = false;
    button(el, 'Retry').click();
    await settle(fixture);
    expect(api.discoverMovies).toHaveBeenCalledTimes(3);
    expect(el.querySelectorAll('kr-media-card')).toHaveLength(3);
  });

  it('shows errors on initial load', async () => {
    setupTest({ api: mockApi({ discoverMovies: async () => { throw new Error('TMDB is unreachable'); } }) });
    const fixture = TestBed.createComponent(DiscoverListPage);
    fixture.componentRef.setInput('media', 'movies');
    fixture.componentRef.setInput('list', 'trending');
    await settle(fixture);
    expect(text(fixture.nativeElement)).toContain('TMDB is unreachable — see Settings → Metadata');
  });
});
