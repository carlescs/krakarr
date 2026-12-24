import { Location } from '@angular/common';
import { Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { describe, expect, it, vi } from 'vitest';
import { BackNavigation } from './back-navigation';

@Component({ template: '' })
class Page {}

async function setup() {
  TestBed.configureTestingModule({ providers: [provideRouter([{ path: '**', component: Page }])] });
  await RouterTestingHarness.create();
  const router = TestBed.inject(Router);
  router.setUpLocationChangeListener();
  const back = TestBed.inject(BackNavigation);
  back.start();
  const historyBack = vi.spyOn(TestBed.inject(Location), 'back');
  return { router, back, historyBack };
}

describe('BackNavigation', () => {
  it('returns to the list as it was, also after its filters changed the URL', async () => {
    const { router, back, historyBack } = await setup();
    await router.navigateByUrl('/library/1');
    await router.navigateByUrl('/library/1?q=alien', { replaceUrl: true });
    await router.navigateByUrl('/movies/2');
    await router.navigateByUrl('/movies/3');

    back.back('/library/1');
    await vi.waitFor(() => expect(router.url).toBe('/movies/2'));
    back.to('/library/1');
    await vi.waitFor(() => expect(router.url).toBe('/library/1?q=alien'));
    expect(historyBack).toHaveBeenCalledTimes(2);
  });

  it('opens the page itself when there is nothing to go back to', async () => {
    const { router, back, historyBack } = await setup();
    await router.navigateByUrl('/movies/2');
    back.back('/library/1');
    await vi.waitFor(() => expect(router.url).toBe('/library/1'));
    await router.navigateByUrl('/calendar');
    await router.navigateByUrl('/movies/2');
    back.to('/library/1'); // Opened from the calendar, not from the list.
    await vi.waitFor(() => expect(router.url).toBe('/library/1'));
    expect(historyBack).not.toHaveBeenCalled();
  });
});
