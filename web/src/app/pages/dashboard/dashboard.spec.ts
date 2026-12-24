import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { Dialogs } from '../../core/dialogs';
import { Events } from '../../core/events';
import { DashboardPanelLayout, DashboardStats, TorrentStatus } from '../../core/models';
import { mockApi, settle, setupTest, text } from '../../../testing/test-setup';
import { DashboardPage, TOP_DOWNLOADS } from './dashboard';
import { PANELS } from './dashboard-layout';

function stats(overrides: Partial<DashboardStats> = {}): DashboardStats {
  return {
    library: {
      movies: { total: 120, monitored: 110, downloaded: 100, missing: 10, unreleased: 3 },
      series: { total: 15, monitored: 14, continuing: 6, ended: 9 },
      episodes: { total: 900, downloaded: 800, missing: 25, airingThisWeek: 3 },
      files: 700, sizeOnDisk: 5 * 1024 ** 4, subtitles: 300,
      resolutions: [{ resolution: 2160, files: 50, size: 2 * 1024 ** 4 }, { resolution: 1080, files: 650, size: 3 * 1024 ** 4 }],
    },
    users: { total: 4, admins: 1, managers: 1, users: 2, topRequesters: [{ username: 'dora', requests: 7 }] },
    requests: {
      total: 9, pending: 2, approved: 6, declined: 1, last30Days: 4,
      recent: [{ id: 1, mediaType: 'Series', title: 'Severance', year: 2022, status: 'Pending', requestedBy: 'dora', requestedAt: '2026-01-01T00:00:00Z' }],
    },
    activity: { grabbed: 12, imported: 10, failed: 1, subtitles: 5, importIssues: 2 },
    recentlyImported: [{ mediaType: 'Movie', id: 3, title: 'Alien', year: 1979, date: '2026-01-01T00:00:00Z' }],
    recentlyAdded: [{ mediaType: 'Series', id: 8, title: 'Andor', year: 2022, date: '2026-01-02T00:00:00Z' }],
    ...overrides,
  };
}

function torrent(id: number, overrides: Partial<TorrentStatus> = {}): TorrentStatus {
  return {
    id, infoHash: `h${id}`, name: `Torrent ${id}`, state: 'Downloading', progress: 50, size: 1000, downloaded: 500, uploaded: 0,
    downloadRate: 100, uploadRate: 10, seeds: 1, leechers: 1, ratio: 0, category: 'movies', savePath: '/d', added: '2026-01-01T00:00:00Z',
    imported: false, client: 'embedded', ...overrides,
  };
}

/** Every panel full width and three rows tall, so it shows everything it can. */
function tall(): DashboardPanelLayout[] {
  return PANELS.map((p, i) => ({ id: p.id, x: 0, y: i * 3, w: 3, h: 3, hidden: false }));
}

describe('DashboardPage', () => {
  it('starts admins off with the setup steps while the library is empty', async () => {
    const empty = stats();
    empty.library.movies.total = empty.library.series.total = 0;
    setupTest({ api: mockApi({ dashboard: async () => empty, rootFolders: async () => [], calendar: async () => [], dashboardLayout: async () => ({ panels: tall() }) }) });
    const fixture = TestBed.createComponent(DashboardPage);
    await settle(fixture);
    expect(fixture.nativeElement.querySelector('[data-section="setup"] a[href="/settings/libraries"]')).not.toBeNull();
    expect(fixture.nativeElement.querySelector('a[href="/activity?event=DownloadFailed"]')).not.toBeNull();
  });

  it('shows library, request, user and activity figures', async () => {
    const api = setupTest({
      api: mockApi({
        dashboard: async () => stats(), dashboardLayout: async () => ({ panels: tall() }), calendar: async () => [],
        recentlyPlayed: async () => ({ enabled: true, items: [{ mediaType: 'Movie', id: 4, title: 'Dune', year: 2021, date: '2026-01-03T00:00:00Z', server: 'Jellyfin', finished: true }] }),
        rootFolders: async () => [{ id: 1, path: '/media/movies', mediaType: 'Movie', accessible: true, freeSpace: 1024 ** 4 }],
      }),
    });
    const fixture = TestBed.createComponent(DashboardPage);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;

    expect(api.dashboard).toHaveBeenCalled();
    expect(text(el, '[data-stat="movies"]')).toContain('120');
    expect(text(el, '[data-stat="movies"]')).toContain('10 missing · 3 not released');
    expect(text(el, '[data-stat="episodes"]')).toContain('of 900 · 25 missing');
    // The missing figures lead to the Wanted page, the rest of the movies card to the movies.
    expect([...el.querySelectorAll('[data-stat="movies"] a')].map(a => a.getAttribute('href'))).toEqual(['/movies', '/wanted']);
    expect(el.querySelector('[data-stat="episodes"] a')?.getAttribute('href')).toBe('/wanted?type=episodes');
    expect(text(el, '[data-stat="disk"]')).toContain('5.0 TB');
    expect(text(el, '[data-stat="requests"]')).toContain('2');
    expect(text(el, '[data-stat="users"]')).toContain('2 staff');
    expect(text(el, '[data-list="resolutions"]')).toContain('2160p');
    expect(text(el, '[data-list="root-folders"]')).toContain('1.0 TB free');
    expect(text(el, '[data-list="requesters"]')).toContain('dora');
    expect(text(el, '[data-list="recent-requests"]')).toContain('Severance');
    expect(text(el, '[data-section="activity"]')).toContain('3 episodes air in the next 7 days');
    expect(text(el, '[data-section="downloads"]')).toContain('2 imports need attention');
    expect(el.querySelector('[data-list="recently-imported"] a[href="/movies/3"]')).not.toBeNull();
    expect(text(el, '[data-section="downloads"]')).toContain('Nothing in the download client.');
    expect(api.recentlyPlayed).toHaveBeenCalledTimes(1);
    expect([...el.querySelectorAll('[data-section="recent"] [role="tab"]')].map(t => t.textContent?.trim())).toEqual(['Imported', 'Added', 'Played']);
  });

  it('summarises live downloads', async () => {
    setupTest({ api: mockApi({ dashboard: async () => stats(), dashboardLayout: async () => ({ panels: tall() }), rootFolders: async () => [], calendar: async () => [] }) });
    const fixture = TestBed.createComponent(DashboardPage);
    const events = TestBed.inject(Events);
    const active = Array.from({ length: TOP_DOWNLOADS + 2 }, (_, i) => torrent(i + 1, { downloadRate: i * 10, movieId: i + 1 }));
    events.downloads.set([...active, torrent(50, { state: 'Seeding', progress: 100, downloaded: 1000 }), torrent(51, { state: 'Error', downloadRate: 0 })]);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;

    expect(text(el, '[data-stat="active"]')).toBe(String(TOP_DOWNLOADS + 2));
    expect(el.querySelectorAll('[data-list="active-downloads"] li')).toHaveLength(TOP_DOWNLOADS);
    // Fastest first.
    expect(text(el, '[data-list="active-downloads"] li')).toContain(`Torrent ${TOP_DOWNLOADS + 2}`);
    expect(text(el, '[data-section="downloads"]')).toContain('and 2 more');
    expect(text(el, '[data-section="downloads"]')).toContain('50.0% of');
    expect(text(el, '[data-section="downloads"]')).toContain('Seeding 1');
    expect(text(el, '[data-section="downloads"]')).toContain('1 download with errors');
  });

  it('shows empty states', async () => {
    setupTest({
      api: mockApi({
        dashboardLayout: async () => ({ panels: [] }),
        dashboard: async () => stats({
          requests: { total: 0, pending: 0, approved: 0, declined: 0, last30Days: 0, recent: [] },
          recentlyImported: [],
          recentlyAdded: [],
          users: { total: 1, admins: 1, managers: 0, users: 0, topRequesters: [] },
        }),
        rootFolders: async () => [],
      }),
    });
    const fixture = TestBed.createComponent(DashboardPage);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    expect(text(el, '[data-section="requests"]')).toContain('No requests yet.');
    expect(text(el, '[data-section="recent"]')).toContain('Nothing imported yet.');
    expect(el.querySelector('[data-list="root-folders"]')).toBeNull();
  });

  describe('layout', () => {
    async function render(saved: DashboardPanelLayout[], extra: Record<string, (...args: never[]) => unknown> = {}) {
      const api = setupTest({
        api: mockApi({ dashboard: async () => stats(), rootFolders: async () => [], calendar: async () => [], dashboardLayout: async () => ({ panels: saved, columns: 6 }), ...extra }),
      });
      const fixture = TestBed.createComponent(DashboardPage);
      await settle(fixture);
      return { api, fixture, el: fixture.nativeElement as HTMLElement };
    }
    /** Panels on show, in reading order. */
    const order = (el: HTMLElement) => [...el.querySelectorAll<HTMLElement>('[data-panel]:not(.hidden)')].map(p => p.dataset['panel']);
    const panel = (el: HTMLElement, id: string) => el.querySelector<HTMLElement>(`[data-panel="${id}"]`)!;
    const cell = (el: HTMLElement, id: string) => panel(el, id)?.dataset['cell'];
    const click = async (fixture: { nativeElement: HTMLElement }, el: HTMLElement, selector: string) => {
      el.querySelector<HTMLButtonElement>(selector)!.click();
      await settle(fixture as never);
    };
    const key = async (fixture: { nativeElement: HTMLElement }, el: HTMLElement, selector: string, k: string) => {
      el.querySelector<HTMLElement>(selector)!.dispatchEvent(new KeyboardEvent('keydown', { key: k, bubbles: true }));
      await settle(fixture as never);
    };
    const savedLayout = (api: unknown) =>
      (api as { saveDashboardLayout: { mock: { calls: DashboardPanelLayout[][][] } } }).saveDashboardLayout.mock.calls[0][0];
    /** jsdom has no layout: a 1000px grid at the page's top-left, 20px gaps and 160px rows: units of 150px, a third 320px. */
    function fakeGrid(el: HTMLElement) {
      const grid = el.querySelector<HTMLElement>('[data-list="panels"]')!;
      grid.style.columnGap = '20px';
      grid.style.rowGap = '20px';
      grid.style.gridAutoRows = '160px';
      vi.spyOn(grid, 'getBoundingClientRect').mockReturnValue({ left: 0, top: 0, width: 1000 } as DOMRect);
    }
    const pointer = (target: HTMLElement, type: string, clientX: number, clientY: number) =>
      target.dispatchEvent(Object.assign(new MouseEvent(type, { bubbles: true, cancelable: true, clientX, clientY, button: 0 }), { pointerId: 1 }));

    it('places every panel in its default cell when nothing is saved', async () => {
      const { el } = await render([]);
      // Re-encoding is off, so the panels under it move up into its row.
      expect(order(el)).toEqual(PANELS.map(p => p.id).filter(id => id !== 'transcoding'));
      expect(panel(el, 'transcoding').classList).toContain('hidden');
      expect(cell(el, 'downloads')).toBe('0,1,4,2');
      expect(cell(el, 'upcoming')).toBe('0,3,6,2');
      expect(panel(el, 'downloads').style.getPropertyValue('--gc')).toBe('1 / span 4');
      expect(panel(el, 'downloads').style.getPropertyValue('--gr')).toBe('2 / span 2');
      expect(el.querySelector('[data-panel-toolbar]')).toBeNull();
      expect(el.querySelector('[data-resize-handle]')).toBeNull();
    });

    it('applies the saved places, sizes and hidden panels', async () => {
      const { el } = await render([
        { id: 'library', x: 0, y: 0, w: 6, h: 1, hidden: false },
        { id: 'gone', x: 0, y: 1, w: 2, h: 1, hidden: false }, // from a later or older version: ignored
        { id: 'downloads', x: 3, y: 1, w: 3, h: 3, hidden: false },
        { id: 'users', x: 0, y: 4, w: 2, h: 1, hidden: true },
      ]);
      const shown = order(el);
      expect(shown.slice(0, 2)).toEqual(['library', 'downloads']);
      expect(shown).not.toContain('users');
      expect(shown).not.toContain('gone');
      expect(cell(el, 'library')).toBe('0,0,6,1');
      // A half on the right; panels float up: nothing is above downloads.
      expect(cell(el, 'downloads')).toBe('3,1,3,3');
      expect(el.querySelector('[data-section="users"]')).toBeNull();
    });

    it('reads layouts saved with widths only', async () => {
      const { el } = await render([{ id: 'library', size: 'Large', hidden: false }, { id: 'activity', size: 'Medium', hidden: false }]);
      expect(order(el).slice(0, 2)).toEqual(['library', 'activity']);
      expect(cell(el, 'library')).toMatch(/^0,0,6,/);
      expect(cell(el, 'activity')).toMatch(/^0,\d+,4,1$/);
    });

    it('scales layouts saved on the three-column grid', async () => {
      const { el } = await render([], { dashboardLayout: async () => ({ panels: [{ id: 'library', x: 1, y: 0, w: 2, h: 3, hidden: false }] }) });
      expect(cell(el, 'library')).toBe('2,0,4,3');
    });

    it('edits and saves the layout', async () => {
      const { api, fixture, el } = await render([], { saveDashboardLayout: async (panels: never) => ({ panels }) });
      await click(fixture, el, '[data-action="customize"]');
      // While editing every panel is placed, re-encoding included, so it can be arranged before it is turned on.
      expect(el.querySelectorAll('[data-panel-toolbar]')).toHaveLength(PANELS.length);
      expect(panel(el, 'transcoding').classList).not.toContain('hidden');
      expect(text(panel(el, 'activity'), '[data-size-label]')).toBe('One third, short');

      // Activity: two rows taller, then one row up.
      const resize = (k: string) => key(fixture, el, '[data-panel="activity"] [data-resize-handle]', k);
      const move = (k: string) => key(fixture, el, '[data-panel="activity"] [data-move-handle]', k);
      await resize('ArrowDown');
      await resize('ArrowDown');
      await resize('ArrowDown'); // already the tallest
      expect(cell(el, 'activity')).toBe('4,1,2,3');
      await move('ArrowUp');
      expect(cell(el, 'activity')).toBe('4,0,2,3');
      expect(cell(el, 'overview')).toBe('0,3,6,1'); // pushed below it

      // Wider: a half, two thirds, full; it moves left to stay on the grid.
      await resize('ArrowRight');
      expect(cell(el, 'activity')).toBe('3,0,3,3');
      expect(text(panel(el, 'activity'), '[data-size-label]')).toBe('Half, tall');
      await resize('ArrowRight');
      expect(cell(el, 'activity')).toBe('2,0,4,3');
      await resize('ArrowRight');
      await resize('ArrowRight'); // already full width
      expect(cell(el, 'activity')).toBe('0,0,6,3');
      for (const _ of [1, 2, 3]) await resize('ArrowLeft');
      expect(cell(el, 'activity')).toBe('0,0,2,3');
      // A third moves through a third, the half and two thirds.
      await move('ArrowRight');
      expect(cell(el, 'activity')).toBe('2,0,2,3');
      await move('ArrowRight');
      expect(cell(el, 'activity')).toBe('3,0,2,3');
      await move('ArrowRight');
      await move('ArrowRight'); // already at the right edge
      expect(cell(el, 'activity')).toBe('4,0,2,3');

      await click(fixture, el, '[data-panel="users"] [data-action="toggle-hidden"]');
      expect(panel(el, 'users')).toBeNull();
      expect(text(el, '[data-hidden-panels]')).toContain('Users');

      await click(fixture, el, '[data-action="save-layout"]');
      const saved = savedLayout(api);
      expect(saved).toHaveLength(PANELS.length);
      expect(saved.find(p => p.id === 'activity')).toEqual({ id: 'activity', x: 4, y: 0, w: 2, h: 3, hidden: false });
      expect(saved.find(p => p.id === 'users')!.hidden).toBe(true);
      expect((api.saveDashboardLayout as unknown as { mock: { calls: unknown[][] } }).mock.calls[0][1]).toBe(6);
      expect(el.querySelector('[data-panel-toolbar]')).toBeNull();
      expect(order(el)).not.toContain('users');
    });

    it('shows hidden panels again from the tray', async () => {
      const { fixture, el } = await render([{ id: 'library', x: 0, y: 0, w: 4, h: 2, hidden: true }]);
      expect(panel(el, 'library')).toBeNull();
      await click(fixture, el, '[data-action="customize"]');
      await click(fixture, el, '[data-show="library"]');
      expect(panel(el, 'library')).not.toBeNull();
      expect(el.querySelector('[data-show="library"]')).toBeNull();
    });

    it('drops the changes on cancel', async () => {
      const { api, fixture, el } = await render([]);
      await click(fixture, el, '[data-action="customize"]');
      await click(fixture, el, '[data-panel="library"] [data-action="toggle-hidden"]');
      await click(fixture, el, '[data-action="cancel-layout"]');
      expect(order(el)).toContain('library');
      expect(api.saveDashboardLayout).not.toHaveBeenCalled();
    });

    it('resets to the default layout', async () => {
      vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValue(true);
      const { api, fixture, el } = await render([{ id: 'recent', x: 0, y: 0, w: 6, h: 1, hidden: false }, { id: 'library', x: 0, y: 1, w: 2, h: 1, hidden: true }],
        { resetDashboardLayout: async () => undefined });
      expect(order(el)[0]).toBe('recent');
      await click(fixture, el, '[data-action="customize"]');
      await click(fixture, el, '[data-action="reset-layout"]');
      expect(api.resetDashboardLayout).toHaveBeenCalled();
      expect(order(el)[0]).toBe('overview');
      expect(order(el)).toContain('library');
    });

    it('falls back to the default layout when it cannot be read', async () => {
      const { el } = await render([], { dashboardLayout: async () => { throw new Error('nope'); } });
      expect(order(el)[0]).toBe('overview');
      expect(cell(el, 'downloads')).toBe('0,1,4,2');
    });

    it('moves a panel by dragging its handle, the others making room', async () => {
      const { api, fixture, el } = await render([], { saveDashboardLayout: async (panels: never) => ({ panels }) });
      await click(fixture, el, '[data-action="customize"]');
      fakeGrid(el);
      // Activity sits in the last third (units of 150px), row 2.
      vi.spyOn(panel(el, 'activity'), 'getBoundingClientRect').mockReturnValue({ left: 680, top: 180, width: 320, height: 160 } as DOMRect);
      const handle = el.querySelector<HTMLElement>('[data-panel="activity"] [data-move-handle]')!;

      pointer(handle, 'pointerdown', 690, 190);
      await settle(fixture);
      expect(el.querySelector('[data-drop-placeholder]')).not.toBeNull();
      const before = order(el);
      pointer(handle, 'pointermove', 15, 5); // its corner near the grid's top-left
      await settle(fixture);
      expect(cell(el, 'activity')).toBe('0,0,2,1');
      expect(cell(el, 'overview')).toBe('0,1,6,1');
      // The panels keep their place in the page while dragging, or the browser would drop the pointer capture.
      expect(order(el)).toEqual(before);
      expect(panel(el, 'activity').style.transform).toBe('translate(5px, -5px)');
      pointer(handle, 'pointerup', 15, 5);
      await settle(fixture);
      expect(el.querySelector('[data-drop-placeholder]')).toBeNull();
      expect(order(el)[0]).toBe('activity'); // in reading order again once dropped
      pointer(handle, 'pointermove', 900, 900); // no longer dragging
      await settle(fixture);
      expect(cell(el, 'activity')).toBe('0,0,2,1');

      // A third dropped at the middle starts at the half (three units in).
      vi.spyOn(panel(el, 'activity'), 'getBoundingClientRect').mockReturnValue({ left: 0, top: 0, width: 320, height: 160 } as DOMRect);
      pointer(handle, 'pointerdown', 10, 10);
      pointer(handle, 'pointermove', 520, 10); // 510px in: three units of 170
      pointer(handle, 'pointerup', 520, 10);
      await settle(fixture);
      expect(cell(el, 'activity')).toBe('3,0,2,1');

      // A half dropped near the first third starts there.
      await key(fixture, el, '[data-panel="activity"] [data-resize-handle]', 'ArrowRight');
      vi.spyOn(panel(el, 'activity'), 'getBoundingClientRect').mockReturnValue({ left: 510, top: 0, width: 490, height: 160 } as DOMRect);
      pointer(handle, 'pointerdown', 520, 10);
      pointer(handle, 'pointermove', 380, 10); // 370px in: nearer a third than the half
      pointer(handle, 'pointerup', 380, 10);
      await settle(fixture);
      expect(cell(el, 'activity')).toBe('2,0,3,1');

      await click(fixture, el, '[data-action="save-layout"]');
      expect(savedLayout(api).find(p => p.id === 'activity')).toMatchObject({ x: 2, y: 0, w: 3 });
    });

    it('resizes a panel by dragging its corner', async () => {
      const { fixture, el } = await render([]);
      await click(fixture, el, '[data-action="customize"]');
      fakeGrid(el);
      vi.spyOn(panel(el, 'activity'), 'getBoundingClientRect').mockReturnValue({ left: 680, top: 180, width: 320, height: 160 } as DOMRect);
      const handle = el.querySelector<HTMLElement>('[data-panel="activity"] [data-resize-handle]')!;

      pointer(handle, 'pointerdown', 1000, 340);
      await settle(fixture);
      expect(el.querySelector('[data-resize-badge]')).not.toBeNull();
      pointer(handle, 'pointermove', 1050, 380); // a little: still a third
      await settle(fixture);
      expect(cell(el, 'activity')).toBe('4,1,2,1');
      pointer(handle, 'pointermove', 1160, 380); // 480px: a half, starting at the middle to stay on the grid
      await settle(fixture);
      expect(cell(el, 'activity')).toBe('3,1,3,1');
      expect(text(el, '[data-resize-badge]')).toBe('Half, short');
      pointer(handle, 'pointermove', 1340, 520); // 660 × 340: two thirds, two rows
      await settle(fixture);
      expect(cell(el, 'activity')).toBe('2,1,4,2');
      expect(text(el, '[data-resize-badge]')).toBe('Two thirds, medium');
      pointer(handle, 'pointerup', 1340, 520);
      await settle(fixture);
      expect(el.querySelector('[data-resize-badge]')).toBeNull();
    });

    const at = (id: string, h: number): DashboardPanelLayout[] => [{ id, x: 0, y: 0, w: 6, h, hidden: false }];
    const busy = () => Array.from({ length: 4 }, (_, i) => torrent(i + 1));

    it('shows only the download figures when the panel is one row tall', async () => {
      const { el, fixture } = await render(at('downloads', 1));
      TestBed.inject(Events).downloads.set(busy());
      await settle(fixture);
      expect(text(el, '[data-stat="active"]')).toBe('4');
      expect(el.querySelector('[data-list="active-downloads"]')).toBeNull();
      expect(text(el, '[data-section="downloads"]')).not.toContain('Overall');
    });

    it('lists the two fastest downloads when the panel is two rows tall', async () => {
      const { el, fixture } = await render(at('downloads', 2));
      TestBed.inject(Events).downloads.set(busy());
      await settle(fixture);
      expect(el.querySelectorAll('[data-list="active-downloads"] li')).toHaveLength(2);
      expect(text(el, '[data-section="downloads"]')).toContain('and 2 more');
    });

    it('keeps the details under the overview figures, when one row tall, only if the six fit on one line', async () => {
      let { el } = await render(at('overview', 1));
      expect(text(el, '[data-stat="movies"]')).toContain('120');
      expect(el.querySelector('[data-stat="movies"] [data-stat-detail]')!.classList).toContain('hidden');
      expect(el.querySelector('[data-stat="movies"] [data-stat-detail]')!.classList).toContain('@4xl:block');
      TestBed.resetTestingModule();
      ({ el } = await render(at('overview', 2)));
      expect(el.querySelector('[data-stat="movies"] [data-stat-detail]')!.classList).not.toContain('hidden');
    });

    it('adds free space and resolutions to the library as it grows', async () => {
      const folders = { rootFolders: async () => [{ id: 1, path: '/media/movies', mediaType: 'Movie', accessible: true, freeSpace: 1024 ** 4 }] };
      let { el } = await render(at('library', 1), folders);
      expect(el.querySelector('[data-list="root-folders"]')).toBeNull();
      expect(el.querySelector('[data-list="resolutions"]')).toBeNull();
      TestBed.resetTestingModule();
      ({ el } = await render(at('library', 2), folders));
      expect(el.querySelector('[data-list="root-folders"]')).not.toBeNull();
      expect(el.querySelector('[data-list="resolutions"]')).toBeNull();
      TestBed.resetTestingModule();
      ({ el } = await render(at('library', 3), folders));
      expect(el.querySelector('[data-list="resolutions"]')).not.toBeNull();
    });
  });
});
