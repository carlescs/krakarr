import { TestBed } from '@angular/core/testing';
import { MockApi, button, mockApi, settle, setupTest, text, type } from '../../../testing/test-setup';
import { ManualImportItem, UserRole } from '../../core/models';
import { ManualImportDialog } from './manual-import';

const item = (name: string, extra: Partial<ManualImportItem> = {}): ManualImportItem =>
  ({ path: `/dl/${name}`, name, size: 1000, episodes: [], episodeNumbers: [], qualityId: 7, languages: [], rejections: [], warnings: [], ...extra });
const episode = (id: number, seasonNumber: number, episodeNumber: number) =>
  ({ id, seasonNumber, episodeNumber, absoluteNumber: id, title: `Part ${id}`, runtime: 40, monitored: true, hasAired: true });
const page = (items: unknown[]) => ({ items, page: 1, pageSize: 200, total: items.length, libraryTotal: items.length });

describe('ManualImportDialog', () => {
  async function render(files: ManualImportItem[], options: { downloadId?: number; role?: UserRole; overrides?: Record<string, (...args: never[]) => unknown> } = {}) {
    const api: MockApi = setupTest({
      role: options.role,
      api: mockApi({
        qualities: async () => [{ id: 7, name: 'WEBDL-1080p', source: 'WebDl', resolution: 1080, weight: 10 }, { id: 9, name: 'Bluray-1080p', source: 'Bluray', resolution: 1080, weight: 12 }],
        languages: async () => ({ all: [{ code: 'en', name: 'English' }, { code: 'es', name: 'Spanish' }], preferred: [] }),
        manualImportFiles: async () => ({ name: 'x', files, truncated: false }),
        manualImport: async () => ({}),
        movies: async () => page([{ id: 3, title: 'Alien', year: 1979 }]),
        seriesList: async () => page([{ id: 4, title: 'Dark', year: 2017 }]),
        episodes: async () => [episode(1, 1, 1), episode(2, 1, 2), episode(3, 2, 1)],
        ...options.overrides,
      }),
    });
    const fixture = TestBed.createComponent(ManualImportDialog);
    if (options.downloadId !== undefined) fixture.componentRef.setInput('downloadId', options.downloadId);
    const closed = vi.fn();
    fixture.componentInstance.closed.subscribe(closed);
    await settle(fixture);
    return { api, fixture, closed, el: fixture.nativeElement as HTMLElement };
  }

  it('selects matched files without rejections and imports them as they are', async () => {
    const { api, fixture, el, closed } = await render([
      item('alien.mkv', { movieId: 3, title: 'Alien', year: 1979, languages: ['en'], releaseGroup: 'GRP' }),
      item('dark.mkv', { seriesId: 4, title: 'Dark', episodes: [{ id: 1, code: 'S01E01' }], rejections: ['Too short'], warnings: ['Really 720p'] }),
    ], { downloadId: 12 });
    expect(api.manualImportFiles).toHaveBeenCalledWith({ downloadId: 12 });
    expect(text(el)).toContain('1 of 2 selected');
    expect(text(el)).toContain('Alien (1979)');
    expect(text(el)).toContain('Dark · S01E01');
    expect(text(el)).toContain('Too short');
    expect(text(el)).toContain('Really 720p');
    expect(text(el)).not.toContain('Move the files');

    button(el, 'Import 1').click();
    await settle(fixture);
    expect(api.manualImport).toHaveBeenCalledWith({
      downloadId: 12, move: false,
      files: [{ path: '/dl/alien.mkv', archiveEntry: undefined, movieId: 3, qualityId: 7, languages: undefined, releaseGroup: 'GRP' }],
    });
    expect(closed).toHaveBeenCalled();
  });

  it('lets the user say what an unknown file is', async () => {
    const { api, fixture, el } = await render([item('x.rar › x.mkv', { path: '/dl/x.rar', archiveEntry: 'x.mkv', rejections: ['Not matched to a title in your library'] })], { downloadId: 12 });
    // The only file opens by itself.
    expect(button(el, 'Import').disabled).toBe(true);
    type(el, 'kr-media-link-picker input', 'dark');
    await settle(fixture);
    button(el, 'Dark').click();
    await settle(fixture);
    expect(text(el)).toContain('choose the episodes');

    type(el, '#manual-import-season', '2');
    await settle(fixture);
    el.querySelector<HTMLInputElement>('[aria-label="Episodes"] input')!.click();
    type(el, '#manual-import-quality', '9');
    type(el, '#manual-import-group', ' MINE ');
    type(el, 'kr-language-picker select', 'es');
    await settle(fixture);
    expect(text(el)).toContain('Dark (2017) · S02E01');
    expect(text(el)).not.toContain('Not matched');
    button(el, 'Import 1').click();
    await settle(fixture);
    expect(api.manualImport).toHaveBeenCalledWith({
      downloadId: 12, move: false,
      files: [{ path: '/dl/x.rar', archiveEntry: 'x.mkv', seriesId: 4, episodeIds: [3], qualityId: 9, languages: ['es'], releaseGroup: 'MINE' }],
    });
  });

  it('applies a series to the other unmatched files, picking the episodes their names say', async () => {
    const { fixture, el } = await render([
      item('a.mkv', { seasonNumber: 1, episodeNumbers: [1] }), item('b.mkv', { seasonNumber: 1, episodeNumbers: [2] }), item('c.mkv', { episodeNumbers: [3] }),
      item('extra.mkv'),
    ], { downloadId: 12 });
    button(el, 'Edit a.mkv').click();
    await settle(fixture);
    type(el, 'kr-media-link-picker input', 'dark');
    await settle(fixture);
    button(el, 'Dark').click();
    await settle(fixture);
    button(el, 'Use this series for the other 2').click();
    await settle(fixture);
    expect(text(el, '[data-row="a.mkv"]')).toContain('S01E01');
    expect(text(el, '[data-row="b.mkv"]')).toContain('S01E02');
    expect(text(el, '[data-row="c.mkv"]')).toContain('S02E01');
    expect(text(el, '[data-row="extra.mkv"]')).toContain('No title');
    expect(button(el, 'Import 3').disabled).toBe(false);
  });

  it('refuses two files for one movie', async () => {
    const { el } = await render([item('a.mkv', { movieId: 3, title: 'Alien' }), item('b.mkv', { movieId: 3, title: 'Alien' })], { downloadId: 12 });
    expect(text(el)).toContain('Two selected files are the same movie or episode.');
    expect(button(el, 'Import 2').disabled).toBe(true);
  });

  it('lists a folder and moves its files when asked', async () => {
    const { api, fixture, el } = await render([item('alien.mkv', { movieId: 3, title: 'Alien' })], { role: 'Manager' });
    expect(api.manualImportFiles).not.toHaveBeenCalled();
    expect(text(el)).not.toContain('Browse…'); // lists the server's folders: admins only
    type(el, '#manual-import-folder', '/dl ');
    await settle(fixture);
    button(el, 'List files').click();
    await settle(fixture);
    expect(api.manualImportFiles).toHaveBeenCalledWith({ path: '/dl' });
    [...el.querySelectorAll('label')].find(l => l.textContent!.includes('Move the files'))!.querySelector('input')!.click();
    await settle(fixture);
    button(el, 'Import 1').click();
    await settle(fixture);
    expect(api.manualImport).toHaveBeenCalledWith(expect.objectContaining({ path: '/dl', move: true }));
  });

  it('shows why a folder cannot be listed', async () => {
    const { fixture, el } = await render([], { overrides: { manualImportFiles: async () => { throw new Error('/etc is outside the root folders'); } } });
    expect(text(el)).toContain('Browse…');
    type(el, '#manual-import-folder', '/etc');
    await settle(fixture);
    button(el, 'List files').click();
    await settle(fixture);
    expect(text(el, '[role=alert]')).toContain('outside the root folders');
  });
});
