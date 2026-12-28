import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { OrganizePreview } from '../../core/models';
import { button, settle, setupTest, text } from '../../../testing/test-setup';
import { OrganizeFilesDialog } from './organize-files';

describe('OrganizeFilesDialog', () => {
  async function render(preview: () => Promise<OrganizePreview>, action: (renameFolder: boolean) => Promise<unknown> = () => Promise.resolve()) {
    setupTest();
    const fixture = TestBed.createComponent(OrganizeFilesDialog);
    const closed = vi.fn();
    fixture.componentInstance.closed.subscribe(closed);
    fixture.componentRef.setInput('title', 'Heat');
    fixture.componentRef.setInput('folderLabel', 'Also rename the movie folder');
    fixture.componentRef.setInput('preview', preview);
    fixture.componentRef.setInput('action', action);
    await settle(fixture);
    return { fixture, closed, el: fixture.nativeElement as HTMLElement };
  }

  it('previews the changes and renames the folder too by default', async () => {
    const action = vi.fn(() => Promise.resolve());
    const { fixture, closed, el } = await render(async () => ({
      path: '/movies/heat', newPath: '/movies/Heat (1995)',
      files: [{ existing: 'heat.mkv', new: 'Heat (1995).mkv' }, { existing: 'b.mkv', new: 'b.mkv', problem: 'another file gets the same name' }],
    }), action);

    expect(text(el)).toContain('→ /movies/Heat (1995)');
    expect(text(el)).toContain('1 of 2 files will be renamed');
    expect(text(el, '[data-files]')).toContain('→ Heat (1995).mkv');
    expect(text(el, '[data-files]')).toContain('Skipped: another file gets the same name');

    button(el, 'Organize').click();
    await settle(fixture);
    expect(action).toHaveBeenCalledWith(true);
    expect(closed).toHaveBeenCalled();
  });

  it('has nothing to do when only the folder differs and it is unticked', async () => {
    const { fixture, el } = await render(async () => ({ path: '/movies/heat', newPath: '/movies/Heat (1995)', files: [] }));
    expect(button(el, 'Organize').disabled).toBe(false);

    el.querySelector<HTMLInputElement>('[data-rename-folder]')!.click();
    await settle(fixture);
    expect(button(el, 'Organize').disabled).toBe(true);
  });

  it('says when everything already matches', async () => {
    const { el } = await render(async () => ({ path: '/movies/Heat (1995)', newPath: null, files: [] }));
    expect(text(el)).toContain('Everything already follows the naming settings.');
    expect(button(el, 'Organize').disabled).toBe(true);
  });

  it('closes when the preview fails, and stays open when starting fails', async () => {
    const failed = await render(() => Promise.reject(new Error('Offline')));
    expect(failed.closed).toHaveBeenCalled();

    TestBed.resetTestingModule();
    const { fixture, closed, el } = await render(
      async () => ({ path: '/movies/heat', files: [{ existing: 'heat.mkv', new: 'Heat (1995).mkv' }] }),
      () => Promise.reject(new Error('Offline')));
    button(el, 'Organize').click();
    await settle(fixture);
    expect(closed).not.toHaveBeenCalled();
    expect(button(el, 'Organize').disabled).toBe(false);
  });
});
