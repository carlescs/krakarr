import { Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { Location } from '@angular/common';
import { RouterTestingHarness } from '@angular/router/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ScrollRestoration } from './scroll-restoration';

@Component({ template: '' })
class Page {}

describe('ScrollRestoration', () => {
  afterEach(() => vi.restoreAllMocks());

  it('starts another section at the top, and goes back once the page is tall enough', async () => {
    let y = 0;
    let max = 5000;
    vi.spyOn(window, 'scrollY', 'get').mockImplementation(() => y);
    vi.spyOn(window, 'scrollTo').mockImplementation(((o: ScrollToOptions) => { y = Math.min(o.top ?? 0, max); }) as typeof window.scrollTo);
    TestBed.configureTestingModule({ providers: [provideRouter([{ path: '**', component: Page }])] });
    await RouterTestingHarness.create('/');
    TestBed.inject(ScrollRestoration).start();
    TestBed.inject(Router).setUpLocationChangeListener();
    const router = TestBed.inject(Router);

    await router.navigateByUrl('/library/1');
    y = 2500;
    await router.navigateByUrl('/library/1?status=missing', { replaceUrl: true });
    expect(y).toBe(2500); // only a filter changed
    await router.navigateByUrl('/movies/2');
    expect(y).toBe(0);

    max = 100; // the list is still loading
    TestBed.inject(Location).back();
    await vi.waitFor(() => expect(router.url).toBe('/library/1?status=missing'));
    await vi.waitFor(() => expect(y).toBe(100));
    max = 5000;
    await vi.waitFor(() => expect(y).toBe(2500));

    window.dispatchEvent(new Event('wheel'));
    y = 2600;
    await new Promise(resolve => setTimeout(resolve, 50));
    expect(y).toBe(2600); // the user's own scrolling wins
  });
});
