import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { Events } from '../../../core/events';
import { DashboardStats, MovieListItem, TorrentStatus } from '../../../core/models';
import { mockApi, settle, setupTest, text } from '../../../../testing/test-setup';
import { SeaChart } from './sea-chart';

const STATS = {
  library: {
    movies: { total: 24, monitored: 24, downloaded: 21, missing: 3, unreleased: 0 }, series: { total: 6, monitored: 6, continuing: 2, ended: 4 },
    episodes: { total: 66, downloaded: 48, missing: 1, airingThisWeek: 1 }, files: 69, sizeOnDisk: 1024 ** 4, subtitles: 0, resolutions: [],
  },
  activity: { grabbed: 0, imported: 6, failed: 0, subtitles: 0, importIssues: 0 },
} as unknown as DashboardStats;

const torrent = (id: number, o: Partial<TorrentStatus> = {}) => ({
  id, infoHash: `h${id}`, name: `Release.${id}`, state: 'Downloading', progress: 50, size: 2 * 1024 ** 3, downloaded: 1024 ** 3,
  downloadRate: 1024 ** 2, uploadRate: 0, imported: false, ...o,
}) as TorrentStatus;

async function render(downloads: TorrentStatus[], rows = 3) {
  const api = setupTest({
    api: mockApi({
      downloadMedia: async () => [
        { id: 1, movieId: 10, title: 'Faust', year: 1926, posterUrl: '/faust.jpg' },
        { id: 2, seriesId: 20, title: 'Judex', episodes: 'S01E10' },
        { id: 3, movieId: 30, title: 'Wings', year: 1927 },
      ],
      movies: async () => ({
        items: [{ id: 10, title: 'Faust' }, { id: 40, title: 'The Unknown' }] as MovieListItem[], page: 1, pageSize: 12, total: 2, libraryTotal: 24,
      }),
    }),
  });
  TestBed.inject(Events).downloads.set(downloads);
  const fixture = TestBed.createComponent(SeaChart);
  fixture.componentRef.setInput('stats', STATS);
  fixture.componentRef.setInput('rows', rows);
  await settle(fixture);
  return { api, fixture, el: fixture.nativeElement as HTMLElement };
}

const ships = (el: HTMLElement) => [...el.querySelectorAll<HTMLElement>('[data-list="ships"] li')];

describe('SeaChart', () => {
  it('sails each download by its title, the closest to land first', async () => {
    const { el } = await render([torrent(2, { seriesId: 20, progress: 10, state: 'Queued' }), torrent(1, { movieId: 10, progress: 64, etaSeconds: 300 })]);
    expect(ships(el)).toHaveLength(2);
    expect(text(ships(el)[0])).toContain('Faust');
    expect(text(ships(el)[0])).toContain('64% downloaded');
    expect(text(ships(el)[0])).toContain('1.0 GB to go');
    expect(ships(el)[0].querySelector('a')!.style.marginLeft).toContain('64%');
    expect(ships(el)[0].querySelector('img')!.getAttribute('src')).toBe('/faust.jpg');
    expect(text(ships(el)[1])).toContain('Judex, S01E10');
    expect(text(ships(el)[1])).toContain('Waiting for a slot');
  });

  it('shows missing movies that are not being downloaded as wanted', async () => {
    const { el } = await render([torrent(1, { movieId: 10 })]);
    expect(text(el, '[data-wanted]')).toBe('3 movies, 1 episode missing');
    expect(text(el, '[data-list="wanted"]')).toBe('The Unknown The Unknown');
  });

  it('marks what needs the user and leads to the downloads', async () => {
    const { el } = await render([
      torrent(1, { movieId: 10, state: 'Error', errorMessage: 'Disk full' }),
      torrent(3, { movieId: 30, state: 'Seeding', progress: 100, importMessage: 'Two video files' }),
    ]);
    const marked = [...el.querySelectorAll<HTMLAnchorElement>('[data-needs-you]')];
    expect(marked.map(a => a.getAttribute('href'))).toEqual(['/downloads', '/downloads']);
    expect(text(marked[0])).toContain('Disk full');
    expect(text(el, '[data-zone="importing"]')).toContain('Two video files');
  });

  it('leaves imported and manual torrents that finished off the chart', async () => {
    const { el } = await render([torrent(1, { movieId: 10, state: 'Seeding', progress: 100, imported: true }), torrent(9, { state: 'Seeding', progress: 100 })]);
    expect(ships(el)).toHaveLength(0);
    expect(text(el, '[data-zone="downloading"]')).toContain('nothing on the way');
    expect(text(el, '[data-zone="importing"]')).toContain('Nothing waiting');
  });

  it('draws only as many as fit and links to the rest', async () => {
    const { el } = await render(Array.from({ length: 8 }, (_, i) => torrent(i + 1)));
    expect(ships(el)).toHaveLength(5);
    expect(text(el, '[data-zone="downloading"]')).toContain('3 more');
  });

  it('shows what is on land', async () => {
    const { el } = await render([]);
    expect(text(el, '[data-stat="chart-movies"]')).toBe('21');
    expect(text(el, '[data-zone="library"]')).toContain('of 66 episodes');
    expect(text(el, '[data-zone="library"]')).toContain('1.0 TB');
  });
});
