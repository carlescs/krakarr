import { TestBed } from '@angular/core/testing';
import { Router } from '@angular/router';
import { afterEach, describe, expect, it } from 'vitest';
import { Events } from '../../core/events';
import { TorrentStatus } from '../../core/models';
import { button, mockApi, settle, setupTest, text, type } from '../../../testing/test-setup';
import { DownloadsPage, fileNameOf, isFinished, matchesFilter, mediaLabel, sortTorrents } from './downloads';

const torrent = (t: Partial<TorrentStatus>): TorrentStatus => ({
  id: 1, infoHash: 'h1', name: 'Alien.1979.1080p', state: 'Downloading', progress: 42, size: 1024, downloaded: 0, uploaded: 0, downloadRate: 0, uploadRate: 0,
  seeds: 3, leechers: 1, ratio: 0, category: 'movies', savePath: '/downloads', added: '2026-01-01T00:00:00Z', imported: false, client: 'embedded', ...t,
});
const torrents = [torrent({ movieId: 3 }), torrent({ id: 2, infoHash: 'h2', name: 'Dark.S01', state: 'Seeding', progress: 100, seriesId: 4 })];

async function render(extra: Record<string, (...args: never[]) => unknown> = {}, url?: string) {
  const api = setupTest({
    api: mockApi({ downloadClientStatus: async () => ({ name: 'embedded', displayName: 'Built-in' }), downloads: async () => torrents, ...extra }),
  });
  if (url) await TestBed.inject(Router).navigateByUrl(url);
  const fixture = TestBed.createComponent(DownloadsPage);
  await settle(fixture);
  return { api, fixture, el: fixture.nativeElement as HTMLElement };
}

describe('DownloadsPage', () => {
  afterEach(() => localStorage.clear());

  it('shows downloading torrents and switches to seeding ones', async () => {
    const { fixture, el } = await render();
    expect(text(el)).toContain('Built-in client');
    expect(text(el)).toContain('Alien.1979.1080p');
    expect(text(el)).not.toContain('Dark.S01');
    expect(el.querySelector('a[href="/movies/3"]')).not.toBeNull();

    button(el, 'Seeding (1)').click();
    await settle(fixture);
    expect(text(el)).toContain('Dark.S01');
    expect(text(el)).not.toContain('Alien.1979.1080p');
    expect(localStorage.getItem('krakarr.downloads.showSeeding')).toBe('true');
  });

  it('lists finished torrents that stopped seeding on the seeding tab', async () => {
    const done = torrent({ id: 3, infoHash: 'h3', name: 'Heat.1995', state: 'Completed', progress: 100, client: 'qbittorrent' });
    const stopped = torrent({ id: 4, infoHash: 'h4', name: 'Ronin.1998', state: 'Paused', progress: 100 });
    const { fixture, el } = await render({ downloads: async () => [...torrents, done, stopped] });
    expect(button(el, 'Downloading (1)')).toBeTruthy();
    expect(text(el)).not.toContain('Heat.1995');
    expect(text(el)).not.toContain('Ronin.1998');

    button(el, 'Seeding (3)').click();
    await settle(fixture);
    expect(text(el)).toContain('Heat.1995');
    expect(text(el)).toContain('Ronin.1998');
    expect(text(el)).toContain('Dark.S01');
  });

  it('lists failed imports and retries or dismisses them', async () => {
    const issues = [
      { id: 7, infoHash: 'h7', name: 'Robin.Hood.S01E10', client: 'embedded', seriesId: 4, message: 'Import failed: no video files', completedAt: '2026-01-02T00:00:00Z', inClient: true },
      { id: 8, infoHash: 'h8', name: 'Gone.Movie', client: 'qbittorrent', movieId: 9, message: 'Removed from qBittorrent', inClient: false },
    ];
    const { api, fixture, el } = await render({
      importIssues: async () => issues, retryImport: async () => undefined, dismissImportIssue: async () => undefined,
    });
    expect(text(el)).toContain('2 imports need attention');
    expect(text(el)).toContain('Import failed: no video files');
    expect(text(el)).toContain('No longer in the download client.');
    // Only the download still in the client can be imported again.
    expect(el.querySelectorAll('button[title="Try the import again"]')).toHaveLength(1);

    button(el, 'Retry import').click();
    await settle(fixture);
    expect(api.retryImport).toHaveBeenCalledWith(7);
    expect(text(el)).toContain('1 import needs attention');

    button(el, 'Dismiss').click();
    await settle(fixture);
    expect(api.dismissImportIssue).toHaveBeenCalledWith(8);
    expect(text(el)).not.toContain('needs attention');
  });

  it('opens the manual import of a failed download or a folder', async () => {
    const issues = [{ id: 7, infoHash: 'h7', name: 'Robin.Hood', client: 'embedded', seriesId: 4, message: 'Import failed', completedAt: '2026-01-02T00:00:00Z', inClient: true }];
    const { api, fixture, el } = await render({ importIssues: async () => issues });
    el.querySelector<HTMLButtonElement>('button[title="Choose the files and what they are"]')!.click();
    await settle(fixture);
    expect(api.manualImportFiles).toHaveBeenCalledWith({ downloadId: 7 });
    button(el, 'Close').click();
    await settle(fixture);
    el.querySelector<HTMLButtonElement>('button[title="Import files from a folder on the server"]')!.click();
    await settle(fixture);
    expect(text(el)).toContain('Folder on the server');
  });

  it('names the movie or series of each download and links to it', async () => {
    const { api, el } = await render({
      downloadMedia: async () => [{ id: 1, movieId: 3, title: 'Alien', year: 1979 }, { id: 2, seriesId: 4, title: 'Dark', year: 2017, episodes: 'S01E01–E03' }],
    });
    expect(api.downloadMedia).toHaveBeenCalledTimes(1);
    const link = el.querySelector('a[data-media-link]') as HTMLAnchorElement;
    expect(link.getAttribute('href')).toBe('/movies/3');
    expect(text(link)).toBe('Alien (1979)');
  });

  it('formats media labels', () => {
    expect(mediaLabel({ id: 1, title: 'Alien', year: 1979 })).toBe('Alien (1979)');
    expect(mediaLabel({ id: 1, title: 'Doctor Who (2005)', year: 2005, episodes: 'S01E01' })).toBe('Doctor Who (2005) · S01E01');
    expect(mediaLabel({ id: 1, title: 'Untitled' })).toBe('Untitled');
  });

  it('opens the tab of the torrent named in the URL and highlights it', async () => {
    const { el } = await render({}, '/?hash=H2');
    expect(text(el)).toContain('Dark.S01');
    expect(el.querySelector('[data-focused]')?.id).toBe('torrent-h2');
  });

  it('only treats complete torrents as finished', () => {
    expect(isFinished(torrent({ state: 'Seeding', progress: 100 }))).toBe(true);
    expect(isFinished(torrent({ state: 'Completed', progress: 100 }))).toBe(true);
    expect(isFinished(torrent({ state: 'Paused', progress: 100 }))).toBe(true);
    expect(isFinished(torrent({ state: 'Paused', progress: 40 }))).toBe(false);
    expect(isFinished(torrent({ state: 'Error', progress: 100 }))).toBe(false);
    expect(isFinished(torrent({ state: 'Downloading', progress: 99 }))).toBe(false);
  });

  it('pauses and removes torrents', async () => {
    const { api, fixture, el } = await render({ pauseDownload: async () => undefined, removeDownload: async () => undefined });
    button(el, '❚❚').click();
    expect(api.pauseDownload).toHaveBeenCalledWith('h1');

    button(el, '✕').click();
    await settle(fixture);
    (el.querySelector('[role="dialog"] input[type="checkbox"]') as HTMLInputElement).click();
    await settle(fixture);
    button(el, 'Remove').click();
    await settle(fixture);
    expect(api.removeDownload).toHaveBeenCalledWith('h1', true);
    expect(TestBed.inject(Events).downloads().map(d => d.infoHash)).toEqual(['h2']);
  });

  it('removes and blocklists a library download', async () => {
    const { api, fixture, el } = await render({ blocklistDownload: async () => undefined });
    button(el, '✕').click();
    await settle(fixture);
    expect(text(el, '[role="dialog"]')).toContain('never grabs this release again');
    button(el, 'Remove and blocklist').click();
    await settle(fixture);
    expect(api.blocklistDownload).toHaveBeenCalledWith('h1');
    expect(TestBed.inject(Events).downloads().map(d => d.infoHash)).toEqual(['h2']);
    expect(el.querySelector('[role="dialog"]')).toBeNull();
  });

  it('offers no blocklist for manual downloads', async () => {
    const { fixture, el } = await render({ downloads: async () => [torrent({})] });
    button(el, '✕').click();
    await settle(fixture);
    expect(text(el, '[role="dialog"]')).not.toContain('Remove and blocklist');
  });

  it('pauses, resumes and removes a selection in bulk', async () => {
    const extra = torrent({ id: 3, infoHash: 'h3', name: 'Heat.1995', state: 'Paused' });
    const { api, fixture, el } = await render({
      downloads: async () => [...torrents, extra],
      bulkDownloads: async () => ({ affected: 2, errors: [] }),
    });
    expect(text(el)).toContain('Select all (2)');
    (el.querySelector('input[aria-label="Select Alien.1979.1080p"]') as HTMLInputElement).click();
    (el.querySelector('input[aria-label="Select Heat.1995"]') as HTMLInputElement).click();
    await settle(fixture);
    expect(text(el)).toContain('2 selected');

    button(el.querySelector('[role="toolbar"]') as HTMLElement, 'Pause').click();
    await settle(fixture);
    expect(api.bulkDownloads).toHaveBeenCalledWith(['h1', 'h3'], 'Pause', false);
    button(el.querySelector('[role="toolbar"]') as HTMLElement, 'Resume').click();
    await settle(fixture);
    expect(api.bulkDownloads).toHaveBeenCalledWith(['h1', 'h3'], 'Resume', false);

    button(el, 'Remove…').click();
    await settle(fixture);
    const dialog = el.querySelector('[role="dialog"]') as HTMLElement;
    expect(text(dialog)).toContain('Remove 2 torrents');
    (dialog.querySelector('input[type="checkbox"]') as HTMLInputElement).click();
    await settle(fixture);
    button(dialog, 'Remove').click();
    await settle(fixture);
    expect(api.bulkDownloads).toHaveBeenCalledWith(['h1', 'h3'], 'Remove', true);
    expect(el.querySelector('[role="dialog"]')).toBeNull();
    expect(text(el)).toContain('Select all');
  });

  it('selects all torrents in the current view only', async () => {
    const { fixture, el } = await render();
    (el.querySelector('input[aria-label="Select all torrents"]') as HTMLInputElement).click();
    await settle(fixture);
    expect(text(el)).toContain('1 selected');
    button(el, 'Seeding (1)').click();
    await settle(fixture);
    expect(text(el)).toContain('Select all (1)');
  });

  it('filters torrents and selects all of the matching ones only', async () => {
    const list = [
      torrent({ infoHash: 'a', name: 'Alien.1979.1080p' }),
      torrent({ infoHash: 'b', name: 'Aliens.1986.2160p' }),
      torrent({ infoHash: 'c', name: 'Heat.1995' }),
    ];
    const { api, fixture, el } = await render({ downloads: async () => list, bulkDownloads: async () => ({ affected: 2, errors: [] }) });
    (el.querySelector('input[aria-label="Select Heat.1995"]') as HTMLInputElement).click();
    type(el, 'input[aria-label="Filter torrents"]', 'alien');
    await settle(fixture);
    expect(text(el)).not.toContain('Heat.1995');
    // The hidden torrent drops out of the selection.
    expect(text(el)).toContain('Select all (2 of 3)');

    (el.querySelector('input[aria-label="Select all torrents"]') as HTMLInputElement).click();
    await settle(fixture);
    expect(text(el)).toContain('2 selected');
    button(el.querySelector('[role="toolbar"]') as HTMLElement, 'Pause').click();
    await settle(fixture);
    expect(api.bulkDownloads).toHaveBeenCalledWith(['a', 'b'], 'Pause', false);

    type(el, 'input[aria-label="Filter torrents"]', 'zzz');
    await settle(fixture);
    expect(text(el)).toContain('No torrents match the filter');
    button(el, 'clear it').click();
    await settle(fixture);
    expect(text(el)).toContain('Heat.1995');
  });

  it('matches every filter word against the name, category and linked title', () => {
    const t = torrent({ name: 'Alien.1979.1080p', category: 'movies' });
    expect(matchesFilter(t, 'alien 1080P')).toBe(true);
    expect(matchesFilter(t, 'alien 1979.1080')).toBe(true);
    expect(matchesFilter(t, 'movies')).toBe(true);
    expect(matchesFilter(t, 'alien 720p')).toBe(false);
    expect(matchesFilter(t, 'ridley', { id: 1, title: 'Alien by Ridley' })).toBe(true);
    expect(matchesFilter(t, '  ')).toBe(true);
  });

  it('sorts by ETA, soonest first, with unknown ETAs last', async () => {
    const list = [
      torrent({ infoHash: 'a', name: 'Slow', etaSeconds: 9000 }),
      torrent({ infoHash: 'b', name: 'Stalled', etaSeconds: undefined }),
      torrent({ infoHash: 'c', name: 'Fast', etaSeconds: 60 }),
      torrent({ infoHash: 'd', name: 'Paused', state: 'Paused', etaSeconds: 30 }),
    ];
    const { fixture, el } = await render({ downloads: async () => list });
    const names = () => [...el.querySelectorAll('input[aria-label^="Select "]:not([aria-label="Select all torrents"])')]
      .map(i => i.getAttribute('aria-label')!.replace('Select ', ''));
    expect(names()).toEqual(['Slow', 'Stalled', 'Fast', 'Paused']); // client order (newest first)

    const select = el.querySelector('#downloads-sort') as HTMLSelectElement;
    select.value = 'eta';
    select.dispatchEvent(new Event('change'));
    await settle(fixture);
    expect(names()).toEqual(['Fast', 'Slow', 'Stalled', 'Paused']);
    expect(JSON.parse(localStorage.getItem('krakarr.downloads.sort')!)).toEqual({ key: 'eta', desc: false });

    button(el, 'Sort ascending').click();
    await settle(fixture);
    expect(names()).toEqual(['Slow', 'Fast', 'Stalled', 'Paused']);
  });

  it('sorts names naturally and numbers by size', () => {
    const list = [torrent({ name: 'Show S10', size: 5 }), torrent({ name: 'show S2', size: 50 }), torrent({ name: 'Alpha', size: 1 })];
    expect(sortTorrents(list, { key: 'name', desc: false }).map(d => d.name)).toEqual(['Alpha', 'show S2', 'Show S10']);
    expect(sortTorrents(list, { key: 'size', desc: true }).map(d => d.size)).toEqual([50, 5, 1]);
  });

  it('adds a magnet link', async () => {
    const empty = { items: [], page: 1, pageSize: 200, total: 0, libraryTotal: 0 };
    const { api, fixture, el } = await render({ addMagnet: async () => undefined, movies: async () => empty, seriesList: async () => empty });
    button(el, '+ Add download').click();
    await settle(fixture);
    type(el, 'textarea', 'magnet:?xt=urn:btih:abc&dn=Some.Movie');
    await settle(fixture);
    button(el.querySelector('[role="dialog"]') as HTMLElement, 'Add').click();
    await settle(fixture);
    expect(api.addMagnet).toHaveBeenCalledWith('magnet:?xt=urn:btih:abc&dn=Some.Movie', 'manual', {});
    expect(el.querySelector('[role="dialog"]')).toBeNull();
  });

  const emptyLibrary = { items: [], page: 1, pageSize: 200, total: 0, libraryTotal: 0 };

  async function addDirect(configure: (dialog: HTMLElement, settled: () => Promise<void>) => Promise<void>) {
    const { api, fixture, el } = await render({ addDirectDownload: async () => undefined, movies: async () => emptyLibrary, seriesList: async () => emptyLibrary });
    button(el, '+ Add download').click();
    await settle(fixture);
    const dialog = el.querySelector('[role="dialog"]') as HTMLElement;
    button(dialog, 'Direct link').click();
    await settle(fixture);
    type(dialog, '#downloads-url', 'https://files.test/Some.Movie.2020.mkv');
    await settle(fixture);
    await configure(dialog, () => settle(fixture));
    button(dialog, 'Add').click();
    await settle(fixture);
    expect(el.querySelector('[role="dialog"]')).toBeNull();
    return api;
  }

  it('adds a direct link with one connection by default', async () => {
    const api = await addDirect(async dialog => { expect(dialog.querySelector('#downloads-connections')).toBeNull(); });
    expect(api.addDirectDownload).toHaveBeenCalledWith(
      { url: 'https://files.test/Some.Movie.2020.mkv', connections: 1, fileName: undefined, checksum: undefined }, 'manual', {});
    expect(api.addMagnet).not.toHaveBeenCalled();
  });

  it('uses several connections for a direct link when asked to', async () => {
    const api = await addDirect(async (dialog, settled) => {
      (dialog.querySelector('input[type="checkbox"]') as HTMLInputElement).click();
      await settled();
      const select = dialog.querySelector('#downloads-connections') as HTMLSelectElement;
      select.selectedIndex = [...select.options].findIndex(o => o.text.trim() === '8');
      select.dispatchEvent(new Event('change'));
      type(dialog, '#downloads-file-name', 'Other.mkv');
      await settled();
    });
    expect(api.addDirectDownload).toHaveBeenCalledWith(
      { url: 'https://files.test/Some.Movie.2020.mkv', connections: 8, fileName: 'Other.mkv', checksum: undefined }, 'manual', {});
  });

  it('shows connections instead of a swarm for direct downloads', async () => {
    const running = torrent({ id: 5, infoHash: 'd1', name: 'File.mkv', client: 'direct', connections: 3, connectionsLimit: 4 });
    const done = torrent({ id: 6, infoHash: 'd2', name: 'Done.mkv', client: 'direct', state: 'Completed', progress: 100 });
    const { fixture, el } = await render({
      downloads: async () => [running, done],
      downloadClientStatus: async () => ({ name: 'embedded', displayName: 'Built-in', connected: true, others: [{ name: 'direct', displayName: 'Direct', connected: true }] }),
    });
    expect(text(el)).toContain('Connections 3 of 4');
    expect(text(el)).not.toContain('Ratio 0');
    expect(text(el)).not.toContain('New torrents:');
    expect(el.querySelector('[title="Download client"]')?.textContent?.trim()).toBe('Direct');

    button(el, 'Finished (1)').click();
    await settle(fixture);
    expect(text(el)).toContain('Done.mkv');
    expect(el.querySelector('button[title="Resume"]')).toBeNull();
  });

  it('reads the file name of a direct link', () => {
    expect(fileNameOf(' https://host.test/a/Some%20Movie.mkv?token=x ')).toBe('Some Movie.mkv');
    expect(fileNameOf('nonsense')).toBe('');
  });

  it('reports an unreachable download client', async () => {
    const { el } = await render({ downloadClientStatus: async () => ({ name: 'qbittorrent', displayName: 'qBittorrent', scope: 'tag krakarr', error: 'connection refused' }) });
    expect(text(el)).toContain('qBittorrent · tag krakarr');
    expect(text(el)).toContain('Cannot reach the download client: connection refused');
  });

  it('labels each torrent with its client when several clients own downloads', async () => {
    const { el } = await render({
      downloadClientStatus: async () => ({
        name: 'qbittorrent', displayName: 'qBittorrent', scope: 'tag krakarr', connected: true,
        others: [{ name: 'embedded', displayName: 'Built-in', connected: false, error: 'port in use' }],
      }),
      downloads: async () => [torrent({}), torrent({ id: 2, infoHash: 'h2', name: 'Heat.1995', client: 'qbittorrent' })],
    });
    expect(text(el)).toContain('New torrents: qBittorrent · tag krakarr');
    expect(text(el)).toContain('Cannot reach the Built-in download client: port in use');
    const badges = [...el.querySelectorAll('[title="Download client"]')].map(b => b.textContent?.trim());
    expect(badges.sort()).toEqual(['Built-in', 'qBittorrent']);
  });

  it('hides client labels when one client owns everything', async () => {
    const { el } = await render();
    expect(el.querySelector('[title="Download client"]')).toBeNull();
    expect(text(el)).not.toContain('New torrents:');
  });
});
