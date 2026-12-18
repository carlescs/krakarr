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

describe('DashboardPage', () => {
  it('shows library, request, user and activity figures', async () => {
    const api = setupTest({
      api: mockApi({
        dashboard: async () => stats(), dashboardLayout: async () => ({ panels: [] }), calendar: async () => [],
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
    setupTest({ api: mockApi({ dashboard: async () => stats(), dashboardLayout: async () => ({ panels: [] }), rootFolders: async () => [], calendar: async () => [] }) });
    const fixture = TestBed.createComponent(DashboardPage);
    const events = TestBed.inject(Events);
    const active = Array.from({ length: TOP_DOWNLOADS + 2 }, (_, i) => torrent(i + 1, { downloadRate: i * 10, movieId: i + 1 }));
    events.downloads.set([...active, torrent(50, { state: 'Seeding', progress: 100, downloaded: 1000 }), torrent(51, { state: 'Error', downloadRate: 0 })]);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;

    expect(text(el, '[data-stat="active"]')).toBe(String(TOP_DOWNLOADS + 2));
    expect(el.querySelectorAll('[data-list="active-downloads"] li').length).toBe(TOP_DOWNLOADS);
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
        api: mockApi({ dashboard: async () => stats(), rootFolders: async () => [], calendar: async () => [], dashboardLayout: async () => ({ panels: saved }), ...extra }),
      });
      const fixture = TestBed.createComponent(DashboardPage);
      await settle(fixture);
      return { api, fixture, el: fixture.nativeElement as HTMLElement };
    }
    const order = (el: HTMLElement) => [...el.querySelectorAll<HTMLElement>('[data-panel]')].map(p => p.dataset['panel']);
    const panel = (el: HTMLElement, id: string) => el.querySelector<HTMLElement>(`[data-panel="${id}"]`)!;
    const click = async (fixture: { nativeElement: HTMLElement }, el: HTMLElement, selector: string) => {
      el.querySelector<HTMLButtonElement>(selector)!.click();
      await settle(fixture as never);
    };

    it('shows every panel in the default order when nothing is saved', async () => {
      const { el } = await render([]);
      expect(order(el)).toEqual(PANELS.map(p => p.id));
      expect(panel(el, 'downloads').className).toContain('xl:col-span-2');
      expect(panel(el, 'upcoming').className).toContain('xl:col-span-3');
      expect(el.querySelector('[data-panel-toolbar]')).toBeNull();
    });

    it('applies the saved order, sizes and hidden panels', async () => {
      const { el } = await render([
        { id: 'library', size: 'Large', hidden: false },
        { id: 'gone', size: 'Small', hidden: false }, // from a later or older version: ignored
        { id: 'downloads', size: 'Small', hidden: false },
        { id: 'users', size: 'Medium', hidden: true },
      ]);
      const shown = order(el);
      expect(shown.slice(0, 2)).toEqual(['library', 'downloads']);
      expect(shown).not.toContain('users');
      expect(shown).not.toContain('gone');
      // Panels missing from the saved layout come after it.
      expect(shown.slice(2)).toEqual(['overview', 'activity', 'transcoding', 'upcoming', 'requests', 'recent']);
      expect(panel(el, 'library').className).toContain('xl:col-span-3');
      expect(panel(el, 'downloads').className).toContain('xl:col-span-1');
      expect(el.querySelector('[data-section="users"]')).toBeNull();
    });

    it('edits and saves the layout', async () => {
      const { api, fixture, el } = await render([], { saveDashboardLayout: async (panels: never) => ({ panels }) });
      await click(fixture, el, '[data-action="customize"]');
      expect(el.querySelectorAll('[data-panel-toolbar]').length).toBe(PANELS.length);

      const handle = el.querySelector<HTMLElement>('[data-panel="activity"] [data-resize-handle]')!;
      handle.dispatchEvent(new KeyboardEvent('keydown', { key: 'End', bubbles: true }));
      await settle(fixture);
      await click(fixture, el, '[data-panel="users"] [data-action="toggle-hidden"]');
      await click(fixture, el, '[data-panel="overview"] [data-action="move-later"]');
      // Hidden panels stay in place while editing, so they can be shown again.
      expect(text(panel(el, 'users'))).toContain('Hidden');
      expect(order(el).slice(0, 2)).toEqual(['downloads', 'overview']);

      await click(fixture, el, '[data-action="save-layout"]');
      const saved = (api.saveDashboardLayout as unknown as { mock: { calls: DashboardPanelLayout[][][] } }).mock.calls[0][0];
      expect(saved.map(p => p.id).slice(0, 3)).toEqual(['downloads', 'overview', 'activity']);
      expect(saved.find(p => p.id === 'activity')!.size).toBe('Large');
      expect(saved.find(p => p.id === 'users')!.hidden).toBe(true);
      expect(saved).toHaveLength(PANELS.length);

      expect(el.querySelector('[data-panel-toolbar]')).toBeNull();
      expect(order(el)).not.toContain('users');
      expect(panel(el, 'activity').className).toContain('xl:col-span-3');
    });

    it('drops the changes on cancel', async () => {
      const { api, fixture, el } = await render([]);
      await click(fixture, el, '[data-action="customize"]');
      await click(fixture, el, '[data-panel="library"] [data-action="toggle-hidden"]');
      await click(fixture, el, '[data-action="cancel-layout"]');
      expect(order(el)).toEqual(PANELS.map(p => p.id));
      expect(api.saveDashboardLayout).not.toHaveBeenCalled();
    });

    it('resets to the default layout', async () => {
      vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValue(true);
      const { api, fixture, el } = await render([{ id: 'recent', size: 'Large', hidden: false }, { id: 'library', size: 'Small', hidden: true }],
        { resetDashboardLayout: async () => undefined });
      expect(order(el)[0]).toBe('recent');
      await click(fixture, el, '[data-action="customize"]');
      await click(fixture, el, '[data-action="reset-layout"]');
      expect(api.resetDashboardLayout).toHaveBeenCalled();
      expect(order(el)).toEqual(PANELS.map(p => p.id));
    });

    it('falls back to the default layout when it cannot be read', async () => {
      const { el } = await render([], { dashboardLayout: async () => { throw new Error('nope'); } });
      expect(order(el)).toEqual(PANELS.map(p => p.id));
    });

    it('resizes a panel with the keyboard on its resize handle', async () => {
      const { fixture, el } = await render([]);
      expect(el.querySelector('[data-resize-handle]')).toBeNull(); // only while editing
      await click(fixture, el, '[data-action="customize"]');
      expect(el.querySelector('[data-set-size]')).toBeNull();

      const handle = () => el.querySelector<HTMLElement>('[data-panel="activity"] [data-resize-handle]')!;
      const key = async (k: string) => {
        handle().dispatchEvent(new KeyboardEvent('keydown', { key: k, bubbles: true }));
        await settle(fixture);
      };
      expect(handle().getAttribute('aria-valuenow')).toBe('1');
      await key('ArrowRight');
      expect(panel(el, 'activity').dataset['size']).toBe('Medium');
      await key('ArrowRight');
      await key('ArrowRight'); // already the widest
      expect(panel(el, 'activity').dataset['size']).toBe('Large');
      expect(handle().getAttribute('aria-valuetext')).toBe('Full width');
      await key('Home');
      expect(panel(el, 'activity').dataset['size']).toBe('Small');

      // Hidden panels have no handle.
      await click(fixture, el, '[data-panel="activity"] [data-action="toggle-hidden"]');
      expect(handle()).toBeNull();
    });

    it('resizes a panel by dragging its resize handle', async () => {
      const { api, fixture, el } = await render([], { saveDashboardLayout: async (panels: never) => ({ panels }) });
      await click(fixture, el, '[data-action="customize"]');
      // jsdom has no layout: a 1000px grid with 20px gaps, so one column is 320px wide.
      const grid = el.querySelector<HTMLElement>('[data-list="panels"]')!;
      grid.style.columnGap = '20px';
      vi.spyOn(grid, 'getBoundingClientRect').mockReturnValue({ width: 1000 } as DOMRect);
      vi.spyOn(panel(el, 'activity'), 'getBoundingClientRect').mockReturnValue({ width: 320 } as DOMRect);

      const handle = el.querySelector<HTMLElement>('[data-panel="activity"] [data-resize-handle]')!;
      const pointer = (type: string, clientX: number) =>
        handle.dispatchEvent(Object.assign(new MouseEvent(type, { bubbles: true, cancelable: true, clientX, button: 0 }), { pointerId: 1 }));

      pointer('pointerdown', 500);
      await settle(fixture);
      expect(el.querySelector('[data-resize-badge]')).not.toBeNull();
      pointer('pointermove', 600); // 420px: still one column
      await settle(fixture);
      expect(panel(el, 'activity').dataset['size']).toBe('Small');
      pointer('pointermove', 850); // 670px: two columns
      await settle(fixture);
      expect(panel(el, 'activity').dataset['size']).toBe('Medium');
      expect(text(el, '[data-resize-badge]')).toBe('Two columns');
      pointer('pointerup', 850);
      await settle(fixture);
      expect(el.querySelector('[data-resize-badge]')).toBeNull();
      pointer('pointermove', 1300); // no longer resizing
      await settle(fixture);
      expect(panel(el, 'activity').dataset['size']).toBe('Medium');

      await click(fixture, el, '[data-action="save-layout"]');
      const saved = (api.saveDashboardLayout as unknown as { mock: { calls: DashboardPanelLayout[][][] } }).mock.calls[0][0];
      expect(saved.find(p => p.id === 'activity')!.size).toBe('Medium');
    });
  });
});
