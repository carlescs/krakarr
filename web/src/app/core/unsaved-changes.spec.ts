import { Injector, runInInjectionContext, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { setupTest } from '../../testing/test-setup';
import { Auth } from './auth';
import { Dialogs } from './dialogs';
import { EditorGuard, SavedValues, UnsavedChanges } from './unsaved-changes';

function setup() {
  setupTest();
  const confirm = vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValue(false);
  const unsaved = TestBed.inject(UnsavedChanges);
  const dirty = { media: false, backups: false };
  runInInjectionContext(TestBed.inject(Injector), () => {
    unsaved.track('media', () => dirty.media, { keptAcrossSections: true });
    unsaved.track('backups', () => dirty.backups);
  });
  return { unsaved, dirty, confirm };
}

describe('UnsavedChanges', () => {
  afterEach(() => vi.restoreAllMocks());

  it('asks only when edits would be lost', async () => {
    const { unsaved, dirty, confirm } = setup();
    expect(await unsaved.confirmLeave('/calendar')).toBe(true);

    dirty.media = true;
    expect(await unsaved.confirmLeave('/settings/users')).toBe(true); // the page keeps them
    expect(confirm).not.toHaveBeenCalled();
    expect(await unsaved.confirmLeave('/calendar')).toBe(false);
    expect(confirm.mock.calls[0][0]).toContain('Media management');

    dirty.backups = true;
    expect(await unsaved.confirmLeave('/settings/users')).toBe(false); // rebuilt when its section opens again
    expect(confirm.mock.calls[1][0]).toContain('Backups');
    expect(confirm.mock.calls[1][0]).not.toContain('Media management');
    expect([...unsaved.sections()]).toEqual(['media', 'backups']);
  });

  it('never holds up signing out', async () => {
    const { unsaved, dirty, confirm } = setup();
    dirty.media = true;
    TestBed.inject(Auth).markLoggedOut();
    expect(await unsaved.confirmLeave('/login')).toBe(true);
    expect(confirm).not.toHaveBeenCalled();
  });
});

describe('EditorGuard', () => {
  afterEach(() => vi.restoreAllMocks());

  it('asks before closing or leaving an edited form', async () => {
    const { unsaved, confirm } = setup();
    const form = signal<{ name: string } | null>(null);
    const editor = runInInjectionContext(TestBed.inject(Injector), () => new EditorGuard('users', form));
    editor.open({ name: 'kim' });
    await editor.close();
    expect(form()).toBeNull();
    expect(confirm).not.toHaveBeenCalled();

    editor.open({ name: 'kim' });
    form()!.name = 'lee'; // ngModel edits in place
    await editor.close();
    expect(form()).not.toBeNull();
    expect(await unsaved.confirmLeave('/settings/media')).toBe(false);
    confirm.mockResolvedValue(true);
    await editor.close();
    expect(form()).toBeNull();
    expect(await unsaved.confirmLeave('/settings/media')).toBe(true);
  });

  it('watches a section together with its page', async () => {
    const { unsaved, dirty } = setup();
    const form = signal<{ name: string } | null>(null);
    const editor = runInInjectionContext(TestBed.inject(Injector), () => new EditorGuard('media', form));
    editor.open({ name: 'a' });
    form.set({ name: 'b' });
    unsaved.check();
    expect([...unsaved.sections()]).toEqual(['media']);
    form.set(null);
    dirty.media = true;
    unsaved.check();
    expect([...unsaved.sections()]).toEqual(['media']);
  });
});

describe('SavedValues', () => {
  it('compares with a copy of the saved value and gives it back', () => {
    const saved = new SavedValues<{ form: { name: string | null; list: number[] } }>();
    const form = { name: null as string | null, list: [1] };
    expect(saved.changed('form', form)).toBe(false);
    saved.set('form', form);
    form.name = '';
    expect(saved.changed('form', form)).toBe(false);
    form.list.push(2);
    expect(saved.changed('form', form)).toBe(true);
    expect(saved.get('form')).toEqual({ name: null, list: [1] });
  });
});
