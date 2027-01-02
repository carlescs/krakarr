import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { Dialogs } from '../../../core/dialogs';
import { button, mockApi, settle, setupTest, text, type } from '../../../../testing/test-setup';
import { UsersSettings } from './users';

const users = [
  { id: 1, username: 'tester', role: 'Admin', createdAt: '2026-01-01T00:00:00Z' },
  { id: 2, username: 'kim', role: 'User', createdAt: '2026-02-01T00:00:00Z' },
];

/** Password typed for a new user; generated so no credential is written in the source. */
const newPassword = crypto.randomUUID();

describe('UsersSettings', () => {
  it('lists users and only lets you delete others', async () => {
    setupTest({ api: mockApi({ users: async () => users }) });
    const fixture = TestBed.createComponent(UsersSettings);
    await settle(fixture);
    const rows = [...fixture.nativeElement.querySelectorAll('tbody tr')] as HTMLElement[];
    expect(text(rows[0])).toContain('tester (you)');
    expect(text(rows[0])).not.toContain('Delete');
    expect(text(rows[1])).toContain('kim');
    expect(text(rows[1])).toContain('Delete');
  });

  it('creates a user', async () => {
    const api = setupTest({ api: mockApi({ users: async () => users, createUser: async () => users[1] }) });
    const fixture = TestBed.createComponent(UsersSettings);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    button(el, '+ Add user').click();
    await settle(fixture);
    type(el, '#user-name', ' lee ');
    type(el, '#user-password', newPassword);
    el.querySelectorAll<HTMLInputElement>('input[type="radio"]')[1].click(); // User, Manager, Admin
    await settle(fixture);
    button(el, 'Save').click();
    await settle(fixture);
    expect(api.createUser).toHaveBeenCalledWith({ username: 'lee', password: newPassword, role: 'Manager', mediaServerAccounts: {} });
    expect(el.querySelector('#user-name')).toBeNull();
  });

  it('shows which staff sign in with just a password', async () => {
    const list = [
      { ...users[0], role: 'Admin' as const, passwordSignInDisabled: true }, { ...users[0], id: 8, username: 'max', role: 'Manager' as const },
      { ...users[0], id: 9, username: 'zoe', role: 'User' as const },
    ];
    setupTest({ api: mockApi({ users: async () => list }) });
    const fixture = TestBed.createComponent(UsersSettings);
    await settle(fixture);
    const rows = [...(fixture.nativeElement as HTMLElement).querySelectorAll('tbody tr')].map(r => text(r as HTMLElement));
    expect(rows.map(r => [r.includes('Passkey only'), r.includes('Password only')])).toEqual([[true, false], [false, true], [false, false]]);
  });

  it('resets the two-factor sign-in of others', async () => {
    const confirm = vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValue(true);
    const list = users.map(u => ({ ...u, twoFactorEnabled: true }));
    const api = setupTest({ api: mockApi({ users: async () => list, resetTwoFactor: async () => { list[1].twoFactorEnabled = false; } }) });
    const fixture = TestBed.createComponent(UsersSettings);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    const rows = [...el.querySelectorAll('tbody tr')] as HTMLElement[];
    expect(text(rows[0])).toContain('2FA');
    button(rows[0], 'Edit').click(); // your own is on the account page
    await settle(fixture);
    expect(() => button(el, 'Reset two-factor')).toThrow();
    button(el, 'Cancel').click();
    await settle(fixture);
    button(rows[1], 'Edit').click();
    await settle(fixture);
    button(el, 'Reset two-factor').click();
    await settle(fixture);
    expect(api.resetTwoFactor).toHaveBeenCalledWith(2);
    expect(() => button(el, 'Reset two-factor')).toThrow();
    confirm.mockRestore();
  });

  it('asks before Cancel throws edits away', async () => {
    const confirm = vi.spyOn(Dialogs.prototype, 'confirm').mockResolvedValue(false);
    setupTest({ api: mockApi({ users: async () => users }) });
    const fixture = TestBed.createComponent(UsersSettings);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    button(el, '+ Add user').click();
    await settle(fixture);
    type(el, '#user-name', 'lee');
    button(el, 'Cancel').click();
    await settle(fixture);
    expect(el.querySelector('#user-name')).not.toBeNull();
    confirm.mockResolvedValue(true);
    button(el, 'Cancel').click();
    await settle(fixture);
    expect(el.querySelector('#user-name')).toBeNull();
    confirm.mockRestore();
  });

  it('links a Jellyfin account, matching by name until one is picked', async () => {
    const api = setupTest({
      api: mockApi({
        users: async () => [users[0], { ...users[1], mediaServerAccounts: { emby: 'e1' } }],
        mediaServerAccounts: async () => [{ server: 'jellyfin', displayName: 'Jellyfin', accounts: [{ id: 'j1', name: 'Kim' }, { id: 'j2', name: 'Anna' }] }],
        updateUser: async () => users[1],
      }),
    });
    const fixture = TestBed.createComponent(UsersSettings);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    const rows = [...el.querySelectorAll('tbody tr')] as HTMLElement[];
    expect(text(rows[1])).toContain('Jellyfin: Kim'); // same name, any case
    expect(rows[0].querySelector('[data-account]')).toBeNull();

    button(rows[1], 'Edit').click();
    await settle(fixture);
    expect(el.querySelector('#user-emby')).toBeNull(); // Emby isn't there now; its link is kept
    const select = el.querySelector<HTMLSelectElement>('#user-jellyfin')!;
    expect([...select.options].map(o => o.textContent?.trim())).toEqual(['Automatic: Kim (same name)', 'Kim', 'Anna']);
    select.selectedIndex = 2;
    select.dispatchEvent(new Event('change'));
    await settle(fixture);
    button(el, 'Save').click();
    await settle(fixture);
    expect(api.updateUser).toHaveBeenCalledWith(2, { username: 'kim', role: 'User', password: null, mediaServerAccounts: { emby: 'e1', jellyfin: 'j2' } });
  });

  it('deletes a user after confirmation', async () => {
    const api = setupTest({ api: mockApi({ users: async () => users, deleteUser: async () => undefined }) });
    const fixture = TestBed.createComponent(UsersSettings);
    await settle(fixture);
    const el = fixture.nativeElement as HTMLElement;
    button(el, 'Delete').click();
    await settle(fixture);
    expect(text(el, 'h2')).toBe('Delete kim?');
    button(el.querySelector('[role="dialog"]') as HTMLElement, 'Delete').click();
    await settle(fixture);
    expect(api.deleteUser).toHaveBeenCalledWith(2);
  });
});
