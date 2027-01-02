import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { CommandInfo, MediaType, BulkOrganizePreview } from '../../core/models';
import { button, mockApi, settle, setupTest, text } from '../../../testing/test-setup';
import { OrganizeTitlesDialog } from './organize-titles';

const command: CommandInfo = { id: 'c', name: 'Organize: 2 movie(s)', status: 'Queued', queued: '' };
const preview: BulkOrganizePreview = {
  checked: 9, titles: 5, titlesWithFiles: 2, folders: 4, files: 2,
  items: [
    { id: 1, title: 'Heat', year: 1995, path: '/movies/heat', newPath: '/movies/Heat (1995)', files: [{ existing: 'heat.mkv', new: 'Heat (1995).mkv' }], fileCount: 1 },
    { id: 2, title: 'Alien', year: 1979, path: '/movies/alien', newPath: '/movies/Alien (1979)', files: [], fileCount: 0 },
  ],
};

describe('OrganizeTitlesDialog', () => {
  async function render(plan: () => Promise<BulkOrganizePreview>, ids = [1, 2], bulkOrganize: () => Promise<CommandInfo> = async () => command, mediaType: MediaType = 'Movie') {
    const api = setupTest({ api: mockApi({ bulkOrganizePreview: plan, bulkOrganize }) });
    const fixture = TestBed.createComponent(OrganizeTitlesDialog);
    const closed = vi.fn();
    fixture.componentInstance.closed.subscribe(closed);
    fixture.componentRef.setInput('mediaType', mediaType);
    fixture.componentRef.setInput('titles', async () => ids);
    await settle(fixture);
    return { api, fixture, closed, el: fixture.nativeElement as HTMLElement };
  }

  it('previews the changes and renames folders too by default', async () => {
    const { api, fixture, closed, el } = await render(async () => preview);
    expect(api.bulkOrganizePreview).toHaveBeenCalledWith('Movie', [1, 2]);
    expect(text(el, '[data-summary]')).toContain('5 of 9 movies will be renamed');
    expect(text(el, '[data-titles]')).toContain('→ /movies/Heat (1995)');
    expect(text(el, '[data-titles]')).toContain('→ Heat (1995).mkv');
    expect(text(el)).toContain('…and 3 more.');

    button(el, 'Organize').click();
    await settle(fixture);
    expect(api.bulkOrganize).toHaveBeenCalledWith('Movie', [1, 2], true);
    expect(closed).toHaveBeenCalled();
  });

  it('leaves out folder changes when they are unticked', async () => {
    const { api, fixture, el } = await render(async () => preview);
    el.querySelector<HTMLInputElement>('[data-rename-folder]')!.click();
    await settle(fixture);
    expect(text(el, '[data-summary]')).toContain('2 of 9 movies');
    expect(text(el, '[data-titles]')).not.toContain('Alien');
    expect(text(el, '[data-titles]')).not.toContain('/movies/Heat (1995)');

    button(el, 'Organize').click();
    await settle(fixture);
    expect(api.bulkOrganize).toHaveBeenCalledWith('Movie', [1, 2], false);
  });

  it('has nothing to do when everything matches or there are no movies', async () => {
    const { el } = await render(async () => ({ checked: 2, titles: 0, titlesWithFiles: 0, folders: 0, files: 0, items: [] }));
    expect(text(el)).toContain('Everything already follows the naming settings.');
    expect(button(el, 'Organize').disabled).toBe(true);

    TestBed.resetTestingModule();
    const none = await render(async () => preview, []);
    expect(none.api.bulkOrganizePreview).not.toHaveBeenCalled();
    expect(button(none.el, 'Organize').disabled).toBe(true);
  });

  it('closes when the preview fails, and stays open when starting fails', async () => {
    const failed = await render(() => Promise.reject(new Error('Offline')));
    expect(failed.closed).toHaveBeenCalled();

    TestBed.resetTestingModule();
    const { fixture, closed, el } = await render(async () => preview, [1], () => Promise.reject(new Error('Offline')));
    button(el, 'Organize').click();
    await settle(fixture);
    expect(closed).not.toHaveBeenCalled();
    expect(button(el, 'Organize').disabled).toBe(false);
  });

  it('lists the first files of a series and counts the rest', async () => {
    const files = [{ existing: 'dark.s01e01.mkv', new: 'Season 01/Dark - S01E01.mkv' }, { existing: 'dark.s01e02.mkv', new: 'Season 01/Dark - S01E02.mkv' }];
    const { api, fixture, el } = await render(async () => ({
      checked: 1, titles: 1, titlesWithFiles: 1, folders: 1, files: 26,
      items: [{ id: 3, title: 'Dark', year: 2017, path: '/tv/dark', newPath: '/tv/Dark (2017)', files, fileCount: 26 }],
    }), [3], undefined, 'Series');
    expect(text(el)).toContain('Organize series');
    expect(text(el)).toContain('Also rename the series folders (1)');
    expect(text(el, '[data-summary]')).toContain('1 of 1 series will be renamed');
    expect(text(el, '[data-titles]')).toContain('→ Season 01/Dark - S01E02.mkv');
    expect(text(el, '[data-titles]')).toContain('…and 24 more files.');

    button(el, 'Organize').click();
    await settle(fixture);
    expect(api.bulkOrganize).toHaveBeenCalledWith('Series', [3], true);
  });
});
