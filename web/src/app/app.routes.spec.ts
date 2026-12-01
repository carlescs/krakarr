import { Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Route, Router, UrlSegment, provideRouter } from '@angular/router';
import { describe, expect, it } from 'vitest';
import { routes, settingsRouteMatcher } from './app.routes';
import { Auth } from './core/auth';
import { Libraries } from './core/libraries';

@Component({ template: '' })
class Blank {}

describe('routes', () => {
  // The old movie, series and people searches are tabs of the one search page now; bookmarks must still land there.
  it.each([
    ['/movies/add', '/discover/search?type=movies'],
    ['/series/add', '/discover/search?type=series'],
    ['/people', '/discover/search?type=people'],
  ])('redirects %s to %s', async (from, to) => {
    const shell = routes.find(r => r.children)!.children!;
    const redirects: Route[] = shell.filter(r => r.redirectTo && typeof r.redirectTo === 'string');
    TestBed.configureTestingModule({
      providers: [provideRouter([...redirects, { path: 'discover/search', component: Blank }, { path: 'people/:id', component: Blank }])],
    });
    const router = TestBed.inject(Router);
    await router.navigateByUrl(from);
    expect(router.url).toBe(to);
    await router.navigateByUrl('/people/6384');
    expect(router.url).toBe('/people/6384');
  });

  // One route for /settings and /settings/<tab>, so switching tabs reuses the page instead of rebuilding it.
  it.each([
    ['/settings', undefined],
    ['/settings/health', 'health'],
  ])('matches %s with the settings route', (url, tab) => {
    const segments = url.split('/').filter(Boolean).map(path => new UrlSegment(path, {}));
    expect(settingsRouteMatcher(segments)?.posParams?.['tab']?.path).toBe(tab);
  });

  it.each(['/settingsx', '/settings/health/extra', '/movies'])('does not match %s with the settings route', url => {
    expect(settingsRouteMatcher(url.split('/').filter(Boolean).map(path => new UrlSegment(path, {})))).toBeNull();
  });

  // The home redirect awaits the status first when it isn't loaded yet; inject() after that await threw NG0203.
  it('sends a plain user to the first library after loading the status', async () => {
    const shell = routes.find(r => r.children)!.children!;
    const home = shell.find(r => r.path === '' && typeof r.redirectTo === 'function')!;
    TestBed.configureTestingModule({
      providers: [
        provideRouter([home, { path: 'library/:libraryId', component: Blank }]),
        { provide: Auth, useValue: { status: () => null, refresh: () => Promise.resolve({ authenticated: true, role: 'User' }) } },
        { provide: Libraries, useValue: { load: () => Promise.resolve([{ id: 3, mediaType: 'Movie' }]) } },
      ],
    });
    const router = TestBed.inject(Router);
    await router.navigateByUrl('/');
    expect(router.url).toBe('/library/3');
  });
});
