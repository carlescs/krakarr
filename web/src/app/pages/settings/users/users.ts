import { DatePipe } from '@angular/common';
import { Component, OnInit, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Api, errorMessage } from '../../../core/api';
import { Auth } from '../../../core/auth';
import { MediaServerAccounts, MediaServerUser, UserAccount, UserRole } from '../../../core/models';
import { Dialogs } from '../../../core/dialogs';
import { Toasts } from '../../../core/toast';
import { EditorGuard } from '../../../core/unsaved-changes';
import { Modal } from '../../../shared/modal/modal';
import { TableSort } from '../../../core/table-sort';
import { SortHeader } from '../../../shared/sort-header/sort-header';

export const ROLE_INFO: Record<UserRole, { label: string; description: string; badge: string }> = {
  Admin: { label: 'Admin', description: 'Everything, including settings, indexers and users.', badge: 'bg-accent-500/15 text-accent-300' },
  Manager: { label: 'Manager', description: 'Adds, searches and removes movies and series, and manages downloads. No settings or users.', badge: 'bg-violet-500/15 text-violet-300' },
  User: { label: 'User', description: 'Browses Discover and the library. Can’t change anything.', badge: 'bg-surface-700 text-slate-300' },
};

interface UserForm { id: number; username: string; role: UserRole; password: string; jellyfinUserId: string | null; embyUserId: string | null; }

export type MediaServerName = 'jellyfin' | 'emby';
const SERVER_LABELS: Record<MediaServerName, string> = { jellyfin: 'Jellyfin', emby: 'Emby' };

/**
 * Admin-only list of accounts with create, edit (role, username, password reset, linked Jellyfin/Emby accounts) and
 * delete. A linked account decides whose watched state the user sees; unlinked users get the account with their name.
 */
@Component({
  selector: 'kr-users-settings',
  imports: [FormsModule, Modal, DatePipe, SortHeader],
  templateUrl: './users.html',
  styleUrl: './users.scss',
})
export class UsersSettings implements OnInit {
  protected readonly auth = inject(Auth);
  private readonly api = inject(Api);
  private readonly toasts = inject(Toasts);
  private readonly dialogs = inject(Dialogs);

  protected readonly roleInfo = ROLE_INFO;
  protected readonly roles: UserRole[] = ['User', 'Manager', 'Admin'];
  protected readonly users = signal<UserAccount[]>([]);
  protected readonly loading = signal(true);
  protected readonly saving = signal(false);
  protected readonly form = signal<UserForm | null>(null);
  protected readonly editor = new EditorGuard('users', this.form);
  protected readonly confirmDelete = signal<UserAccount | null>(null);
  /** Accounts on the media servers that are set up; servers left null aren't offered for linking. */
  protected readonly accounts = signal<MediaServerAccounts>({ jellyfin: null, emby: null });
  protected readonly servers: MediaServerName[] = ['jellyfin', 'emby'];
  protected readonly serverLabels = SERVER_LABELS;
  protected readonly sort = new TableSort(this.users, {
    username: u => u.username,
    role: u => this.roles.indexOf(u.role),
    created: u => Date.parse(u.createdAt),
  });

  async ngOnInit() { await Promise.all([this.load(), this.loadAccounts()]); }

  private async loadAccounts() {
    // Linking is optional: an unreachable server just isn't offered.
    try { this.accounts.set(await this.api.mediaServerAccounts()); }
    catch { /* keep none */ }
  }

  /** The server account the user sees: the linked one, else the one with the same name (ignoring case). */
  protected accountOf(server: MediaServerName, username: string, linked: string | null | undefined): MediaServerUser | null {
    const list = this.accounts()[server];
    if (!list) return null;
    if (linked) return list.find(a => a.id === linked) ?? { id: linked, name: null };
    const name = username.trim().toLowerCase();
    return list.find(a => (a.name ?? '').trim().toLowerCase() === name) ?? null;
  }

  /** Label of the "automatic" choice: who the user gets when not linked. */
  protected automaticLabel(server: MediaServerName, username: string): string {
    const match = this.accountOf(server, username, null);
    return match ? `Automatic: ${match.name || match.id} (same name)` : 'Automatic: the default user from the media server settings';
  }

  /** The server's accounts, plus a linked one the server no longer lists, so the select can still show it. */
  protected optionsFor(server: MediaServerName, linked: string | null): MediaServerUser[] {
    const list = this.accounts()[server] ?? [];
    return linked && !list.some(a => a.id === linked) ? [...list, { id: linked, name: `Unknown account (${linked})` }] : list;
  }

  protected linkedField(server: MediaServerName): 'jellyfinUserId' | 'embyUserId' {
    return server === 'jellyfin' ? 'jellyfinUserId' : 'embyUserId';
  }

  private async load() {
    try { this.users.set(await this.api.users()); }
    catch (e) { this.toasts.error(errorMessage(e)); }
    finally { this.loading.set(false); }
  }

  edit(u: UserAccount | null) {
    this.editor.open(u
      ? { id: u.id, username: u.username, role: u.role, password: '', jellyfinUserId: u.jellyfinUserId ?? null, embyUserId: u.embyUserId ?? null }
      : { id: 0, username: '', role: 'User', password: '', jellyfinUserId: null, embyUserId: null });
  }

  async save(f: UserForm) {
    this.saving.set(true);
    try {
      const username = f.username.trim();
      const links = { jellyfinUserId: f.jellyfinUserId || null, embyUserId: f.embyUserId || null };
      if (f.id) {
        await this.api.updateUser(f.id, { username, role: f.role, password: f.password || null, ...links });
        // Renaming yourself changes the name shown in the header.
        if (this.users().find(u => u.id === f.id)?.username === this.auth.status()?.username) await this.auth.refresh();
      } else {
        await this.api.createUser({ username, password: f.password, role: f.role, ...links });
      }
      this.form.set(null);
      this.toasts.success('User saved');
      await this.load();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.saving.set(false);
    }
  }

  /** The edited user, when they have two-factor sign-in an admin can reset (their own is on the account page). */
  protected twoFactorUser(id: number): UserAccount | null {
    return this.users().find(u => u.id === id && u.twoFactorEnabled && u.username !== this.auth.status()?.username) ?? null;
  }

  async resetTwoFactor(u: UserAccount) {
    const message = `Turn off two-factor sign-in for ${u.username}? They are signed out everywhere and can then sign in with just their password.`;
    if (!(await this.dialogs.confirm(message, { title: 'Reset two-factor sign-in', okLabel: 'Reset', danger: true }))) return;
    try {
      await this.api.resetTwoFactor(u.id);
      this.toasts.success(`Two-factor sign-in turned off for ${u.username}`);
      await this.load();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    }
  }

  async remove(u: UserAccount) {
    try {
      await this.api.deleteUser(u.id);
      this.confirmDelete.set(null);
      this.toasts.success(`${u.username} deleted`);
      await this.load();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    }
  }
}
