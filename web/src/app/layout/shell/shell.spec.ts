import { Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { describe, expect, it, vi } from 'vitest';
import { Auth } from '../../core/auth';
import { Events } from '../../core/events';
import { libraryIconPath } from '../../core/libraries';
import { Notifications } from '../../core/notifications';
import { TorrentStatus, UserRole } from '../../core/models';
import { button, mockApi, settle, setupTest, text, testLibrary } from '../../../testing/test-setup';
import { PageTitle } from '../../core/page-title';
import { Place } from '../../core/place';
import { Shell } from './shell';

@Component({ template: '' })
class Page {}

const LIBRARIES = [testLibrary(1, 'Movies', 'Movie'), testLibrary(2, 'Series', 'Series'), testLibrary(3, 'Anime', 'Series', { icon: 'torii' })];

async function render(role: UserRole, overrides: Parameters<typeof mockApi>[0] = {}) {
  const api = mockApi({ libraries: async () => LIBRARIES, watchedEnabled: async () => ({ enabled: true }), ...overrides });
  setupTest({ role, api, providers: [provideRouter([{ path: '**', component: Page }])] });
  const events = TestBed.inject(Events);
  vi.spyOn(events, 'start').mockResolvedValue();
  vi.spyOn(events, 'stop').mockResolvedValue();
  const fixture = TestBed.createComponent(Shell);
  await settle(fixture);
  return { fixture, events, api, el: fixture.nativeElement as HTMLElement };
}

const navLabels = (el: HTMLElement) => [...el.querySelectorAll('aside nav[aria-label="Sidebar"] a')].map(a => text(a as HTMLElement));

describe('Shell', () => {
  it('shows admins every section', async () => {
    const { el, events } = await render('Admin');
    expect(events.start).toHaveBeenCalled();
    expect(navLabels(el)).toEqual(['Dashboard', 'Discover', 'Movies', 'Series', 'Anime', 'Calendar', 'Requests', 'Watched', 'Downloads', 'Wanted', 'Search releases', 'Activity', 'Subtitles', 'Re-encoding', 'Indexers', 'Settings']);
    // Libraries link to their own list, with the icon they were given.
    const anime = [...el.querySelectorAll<HTMLAnchorElement>('aside nav[aria-label="Sidebar"] a')].find(a => text(a) === 'Anime')!;
    expect(anime.getAttribute('href')).toBe('/library/3');
    expect(anime.querySelector('path')?.getAttribute('d')).toBe(libraryIconPath('torii'));
    // The phone tab bar shows the first two libraries.
    expect([...el.querySelectorAll('nav[aria-label="Primary"] a')].map(a => text(a as HTMLElement))).toEqual(['Dashboard', 'Movies', 'Series', 'Downloads']);
  });

  it('skips the navigation', async () => {
    const { el } = await render('User');
    document.body.append(el);
    expect(el.querySelector('a, button')).toBe(button(el, 'Skip to content')); // the first Tab stop
    button(el, 'Skip to content').click();
    expect(document.activeElement).toBe(el.querySelector('main'));
    el.remove();
  });

  it('opens Find titles with / or Ctrl+K', async () => {
    const { fixture } = await render('User');
    const router = TestBed.inject(Router);
    const press = async (init: KeyboardEventInit) => {
      document.body.dispatchEvent(new KeyboardEvent('keydown', { bubbles: true, cancelable: true, ...init }));
      await settle(fixture);
    };
    await press({ key: '/' });
    expect(router.url).toBe('/discover/search');
    await router.navigateByUrl('/calendar');
    await press({ key: 'k', ctrlKey: true });
    expect(router.url).toBe('/discover/search');
    // On the page itself, the page answers: the term searched for stays.
    await router.navigateByUrl('/discover/search?q=dune');
    await press({ key: '/' });
    expect(router.url).toBe('/discover/search?q=dune');
  });

  it('hides admin and staff pages from plain users', async () => {
    const { el } = await render('User');
    expect(navLabels(el)).toEqual(['Discover', 'Movies', 'Series', 'Anime', 'Calendar', 'Requests', 'Watched']);
    expect(text(el)).not.toContain('↓');
  });

  it('badges active downloads, pending requests and re-encodes', async () => {
    const { fixture, el, events } = await render('Manager', { transcodeQueueCount: async () => ({ queued: 3, running: 2 }) });
    events.downloads.set([
      { state: 'Downloading', downloadRate: 1024, uploadRate: 0 },
      { state: 'Seeding', downloadRate: 0, uploadRate: 2048 },
    ] as TorrentStatus[]);
    TestBed.inject(Notifications).items.set([
      { id: 'requests.pending', kind: 'request', title: 'Requests', count: 4, severity: 'Info', link: '/requests' },
      { id: 'watched.pending', kind: 'movie', title: 'Watched', count: 2, severity: 'Info', link: '/watched' },
      { id: 'watched.approval', kind: 'movie', title: 'Watched', count: 1, severity: 'Info', link: '/watched' },
    ]);
    await settle(fixture);
    const nav = navLabels(el);
    expect(nav).toContain('Downloads1');
    expect(nav).toContain('Requests4');
    expect(nav).toContain('Watched3');
    expect(nav).toContain('Re-encoding5');
  });

  for (const role of ['Admin', 'User'] as UserRole[]) {
    it(`links ${role.toLowerCase()}s to search from the top bar`, async () => {
      const { el } = await render(role);
      expect(el.querySelector('header a[aria-label="Find titles"]')?.getAttribute('href')).toBe('/discover/search');
    });
  }

  it('shows Settings in the sidebar, not the account menu, and signs out', async () => {
    const { fixture, el, events, api } = await render('Admin', { logout: async () => undefined });
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
    expect(el.querySelector('aside a[href="/settings"]')).not.toBeNull();
    (el.querySelector('header button[aria-label="Account menu"]') as HTMLButtonElement).click();
    await settle(fixture);
    expect(el.querySelector('header a[href="/account"]')).not.toBeNull();
    expect(el.querySelector('header a[href="/settings"]')).toBeNull();
    button(el, 'Sign out').click();
    await settle(fixture);
    expect(api.logout).toHaveBeenCalled();
    expect(events.stop).toHaveBeenCalled();
    expect(navigate).toHaveBeenCalledWith('/login');
  });

  it('slides the settings menu over the main menu and back', async () => {
    const { fixture, el } = await render('Admin');
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
    const main = el.querySelector('aside nav[aria-label="Sidebar"]')!;
    const settings = el.querySelector('aside nav[aria-label="Settings"]')!;
    expect(settings.hasAttribute('inert')).toBe(true);
    expect(main.hasAttribute('inert')).toBe(false);

    (el.querySelector('aside a[href="/settings"]') as HTMLAnchorElement).click();
    await settle(fixture);
    expect(navigate).toHaveBeenCalled();
    expect(settings.hasAttribute('inert')).toBe(false);
    expect(main.hasAttribute('inert')).toBe(true);
    expect([...settings.querySelectorAll('a')].map(a => a.getAttribute('href'))).toEqual(expect.arrayContaining(
      ['/settings/media', '/settings/reencoding', '/settings/reencoding-rules', '/settings/encoders', '/settings/general']));

    button(settings as HTMLElement, 'Settings').click();
    await settle(fixture);
    expect(settings.hasAttribute('inert')).toBe(true);
    expect(main.hasAttribute('inert')).toBe(false);
  });

  it('hides Settings from non-admins', async () => {
    const { el } = await render('Manager');
    expect(el.querySelector('a[href="/settings"]')).toBeNull();
    expect(el.querySelector('aside nav[aria-label="Settings"]')).toBeNull();
  });

  it('asks staff for a second factor and reconnects once their role is back', async () => {
    const { fixture, events, el } = await render('User');
    const auth = TestBed.inject(Auth);
    auth.status.update(s => ({ ...s!, secondFactorRequired: true }));
    await settle(fixture);
    expect(text(el, '[role="alert"]')).toContain('Your role needs a second factor');
    expect(el.querySelector('[role="alert"] a')?.getAttribute('href')).toBe('/account');
    expect(events.start).toHaveBeenCalledTimes(1);

    auth.status.update(s => ({ ...s!, role: 'Admin', secondFactorRequired: false }));
    await settle(fixture);
    expect(el.querySelector('[role="alert"]')).toBeNull();
    expect(events.stop).toHaveBeenCalledTimes(1);
    expect(events.start).toHaveBeenCalledTimes(2);
  });

  it('surfaces a reconnecting badge in the top bar when the live connection drops', async () => {
    const { fixture, el, events } = await render('User');
    expect(el.querySelector('header output')).toBeNull();
    events.settled.set(true);
    events.connected.set(false);
    await settle(fixture);
    const status = el.querySelector('header output') as HTMLElement;
    expect(text(status)).toBe('Reconnecting…');
    (status.closest('button') as HTMLButtonElement).click();
    expect(events.start).toHaveBeenCalledTimes(2);
  });

  it('lists Watched only while the feature is on, and drops the heading of a group of one', async () => {
    const { el } = await render('User', { watchedEnabled: async () => ({ enabled: false }) });
    expect(navLabels(el)).toEqual(['Discover', 'Movies', 'Series', 'Anime', 'Calendar', 'Requests']);
    expect(text(el, 'aside nav[aria-label="Sidebar"]')).toBe('BrowseDiscoverMoviesSeriesAnimeCalendarRequests');
  });

  it("shows a title under its library, with its name and a back button in the phone's top bar", async () => {
    const { fixture, el } = await render('Admin');
    const router = TestBed.inject(Router);
    const active = () => [...el.querySelectorAll('[aria-current="true"]')].map(a => text(a as HTMLElement));
    const back = () => el.querySelector<HTMLButtonElement>('header button[aria-label="Back"]');

    await router.navigateByUrl('/library/3?status=missing');
    await settle(fixture);
    expect(active()).toEqual(['Anime']);
    expect(back()).toBeNull();

    await router.navigateByUrl('/series/7');
    TestBed.inject(Place).setLibrary('/series/7', 2);
    TestBed.inject(PageTitle).set('Lost');
    await settle(fixture);
    expect(active()).toEqual(['Series', 'Series']); // the sidebar and the tab bar
    expect(text(el, '[data-page-title]')).toBe('Lost');
    expect(back()).not.toBeNull();

    await router.navigateByUrl('/people/4');
    await settle(fixture);
    expect(active()).toEqual(['Discover']);
  });
});
