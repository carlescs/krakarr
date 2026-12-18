import { CdkVirtualScrollViewport } from '@angular/cdk/scrolling';
import { TestBed } from '@angular/core/testing';
import { By } from '@angular/platform-browser';
import { describe, expect, it } from 'vitest';
import { movieItems } from '../../core/discover';
import { settle, setupTest } from '../../../testing/test-setup';
import { DiscoverGrid } from './discover-grid';

const items = (n: number) => movieItems(Array.from({ length: n }, (_, i) => ({ tmdbId: i + 1, title: `Movie ${i + 1}`, year: 2020, runtime: 0 })) as never);

async function create(count: number, canLoadMore: boolean) {
  setupTest();
  const fixture = TestBed.createComponent(DiscoverGrid);
  fixture.componentRef.setInput('items', items(count));
  fixture.componentRef.setInput('canLoadMore', canLoadMore);
  let requests = 0;
  fixture.componentInstance.loadMore.subscribe(() => requests++);
  await settle(fixture);
  return { fixture, requests: () => requests };
}

describe('DiscoverGrid', () => {
  it('asks for more when every row is already rendered', async () => {
    const { requests } = await create(4, true);
    expect(requests()).toBeGreaterThan(0);
  });

  it('does not ask while it may not load more', async () => {
    const { requests } = await create(4, false);
    expect(requests()).toBe(0);
  });

  it('renders only the visible rows and asks for more near the end', async () => {
    const { fixture, requests } = await create(60, true);
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelectorAll('kr-media-card').length).toBeLessThan(60);
    expect(requests()).toBe(0);

    const viewport = fixture.debugElement.query(By.directive(CdkVirtualScrollViewport)).componentInstance as CdkVirtualScrollViewport;
    viewport.setRenderedRange({ start: 6, end: 12 });
    await settle(fixture);
    expect(requests()).toBe(1);
  });
});
