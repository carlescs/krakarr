import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { CommandInfo, MovieOrganizePreview } from '../../core/models';
import { button, mockApi, settle, setupTest, text } from '../../../testing/test-setup';
import { OrganizeMoviesDialog } from './organize-movies';

const command: CommandInfo = { id: 'c', name: 'Organize: 2 movie(s)', status: 'Queued', queued: '' };
const preview: MovieOrganizePreview = {
  checked: 9, movies: 5, folders: 4, files: 2,
  items: [
    { id: 1, title: 'Heat', year: 1995, path: '/movies/heat', newPath: '/movies/Heat (1995)', file: { existing: 'heat.mkv', new: 'Heat (1995).mkv' } },
    { id: 2, title: 'Alien', year: 1979, path: '/movies/alien', newPath: '/movies/Alien (1979)', file: null },
  ],
};

describe('OrganizeMoviesDialog', () => {
  async function render(plan: () => Promise<MovieOrganizePreview>, ids = [1, 2], organizeMovies: () => Promise<CommandInfo> = async () => command) {
    const api = setupTest({ api: mockApi({ moviesOrganizePreview: plan, organizeMovies }) });
    const fixture = TestBed.createComponent(OrganizeMoviesDialog);
    const closed = vi.fn();
    fixture.componentInstance.closed.subscribe(closed);
    fixture.componentRef.setInput('movies', async () => ids);
    await settle(fixture);
    return { api, fixture, closed, el: fixture.nativeElement as HTMLElement };
  }

  it('previews the changes and renames folders too by default', async () => {
    const { api, fixture, closed, el } = await render(async () => preview);
    expect(api.moviesOrganizePreview).toHaveBeenCalledWith([1, 2]);
    expect(text(el, '[data-summary]')).toContain('5 of 9 movies will be renamed');
    expect(text(el, '[data-movies]')).toContain('→ /movies/Heat (1995)');
    expect(text(el, '[data-movies]')).toContain('→ Heat (1995).mkv');
    expect(text(el)).toContain('…and 3 more.');

    button(el, 'Organize').click();
    await settle(fixture);
    expect(api.organizeMovies).toHaveBeenCalledWith([1, 2], true);
    expect(closed).toHaveBeenCalled();
  });

  it('leaves out folder changes when they are unticked', async () => {
    const { api, fixture, el } = await render(async () => preview);
    el.querySelector<HTMLInputElement>('[data-rename-folder]')!.click();
    await settle(fixture);
    expect(text(el, '[data-summary]')).toContain('2 of 9 movies');
    expect(text(el, '[data-movies]')).not.toContain('Alien');
    expect(text(el, '[data-movies]')).not.toContain('/movies/Heat (1995)');

    button(el, 'Organize').click();
    await settle(fixture);
    expect(api.organizeMovies).toHaveBeenCalledWith([1, 2], false);
  });

  it('has nothing to do when everything matches or there are no movies', async () => {
    const { el } = await render(async () => ({ checked: 2, movies: 0, folders: 0, files: 0, items: [] }));
    expect(text(el)).toContain('Everything already follows the naming settings.');
    expect(button(el, 'Organize').disabled).toBe(true);

    TestBed.resetTestingModule();
    const none = await render(async () => preview, []);
    expect(none.api.moviesOrganizePreview).not.toHaveBeenCalled();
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
});
