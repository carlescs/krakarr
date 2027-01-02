import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Api, errorMessage } from '../../../core/api';
import { MediaServer, MediaServerConnection, MediaServerTestResult, MediaServerUser, PathMapping, WatchedMovieSettings } from '../../../core/models';
import { Dialogs } from '../../../core/dialogs';
import { Toasts } from '../../../core/toast';
import { SavedValues, UnsavedChanges } from '../../../core/unsaved-changes';
import { WatchedFeature } from '../../../core/watched';
import { PluginFields } from '../../../shared/plugin-fields/plugin-fields';
import { Plugins } from '../../../shared/plugins/plugins';

const defaultWatched = (): WatchedMovieSettings => ({ enabled: false, requireApproval: true, remindAfterDays: 7 });

/** What a server starts with. Without accounts its play status is somebody's own, so showing it to everybody is a choice. */
const blank = (server: MediaServer): MediaServerConnection =>
  ({ settings: {}, refreshLibrary: true, pathMappings: [], playStatus: server.accounts, defaultAccount: null });

/**
 * Admin-only media servers, which come from plugins. Only the servers in use show a panel: the picker at the top adds one,
 * the ✕ on a panel removes it with its settings. A panel has the fields its plugin asks for, and what Krakarr does with any
 * server: rescan a folder right after files in it changed, show what was watched, and map Krakarr's library paths to those it
 * sees. With a server in use, the "Watched movies" card turns on asking requesters and staff whether to delete movies once
 * they were watched.
 */
@Component({
  selector: 'kr-media-server-settings',
  imports: [FormsModule, PluginFields, Plugins],
  templateUrl: './media-servers.html',
  styleUrl: './media-servers.scss',
})
export class MediaServerSettings implements OnInit {
  private readonly api = inject(Api);
  private readonly toasts = inject(Toasts);
  private readonly dialogs = inject(Dialogs);
  private readonly watchedFeature = inject(WatchedFeature);
  private readonly unsaved = inject(UnsavedChanges);

  protected readonly servers = signal<MediaServer[]>([]);
  /** The form of each server with a panel, by its name. */
  protected readonly forms = signal<Readonly<Record<string, MediaServerConnection>>>({});
  protected readonly inUse = computed(() => this.servers().filter(s => this.forms()[s.name]));
  protected readonly inUseNames = computed(() => this.inUse().map(s => s.displayName).join(', '));
  protected readonly available = computed(() => this.servers().filter(s => s.available && !this.forms()[s.name]));
  protected readonly watched = signal<WatchedMovieSettings>(defaultWatched());
  protected readonly loaded = signal(false);
  protected readonly results = signal<Readonly<Record<string, MediaServerTestResult | undefined>>>({});
  protected readonly testing = signal<string | null>(null);
  protected readonly saving = signal(false);
  protected readonly removing = signal<string | null>(null);
  /** Accounts of the servers that have them, to pick the default one (absent until loaded). */
  private readonly accounts = signal<Readonly<Record<string, MediaServerUser[] | undefined>>>({});
  protected readonly accountsError = signal<Readonly<Record<string, string | undefined>>>({});
  protected readonly loadingAccounts = signal<string | null>(null);

  private readonly savedServers = new SavedValues<Record<string, MediaServerConnection>>();
  private readonly savedWatched = new SavedValues<{ watched: WatchedMovieSettings }>();

  constructor() {
    this.unsaved.track('media-servers', () => this.inUse().some(s => this.changed(s)) || this.savedWatched.changed('watched', this.watched()));
  }

  private changed(server: MediaServer) { return this.savedServers.changed(server.name, this.forms()[server.name]); }

  async ngOnInit() {
    try {
      const [servers, watched] = await Promise.all([this.api.mediaServers(), this.api.settings('watched')]);
      this.watched.set({ ...defaultWatched(), ...watched });
      this.savedWatched.set('watched', this.watched());
      for (const s of servers) this.apply(s);
      this.servers.set(servers);
      this.loaded.set(true);
      // Fill the account pickers; failures just leave them to the "Load accounts" button.
      for (const s of this.inUse()) if (s.accounts) void this.loadAccounts(s, true);
    } catch (e) {
      this.toasts.error(errorMessage(e));
    }
  }

  /** Servers came or went with their plugins. Panels with edits keep them. */
  protected async reload() {
    try {
      const servers = await this.api.mediaServers();
      const edited = new Set(this.inUse().filter(s => this.changed(s)).map(s => s.name));
      for (const s of servers) if (!edited.has(s.name)) this.apply(s);
      this.servers.set(servers);
      this.unsaved.check();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    }
  }

  /** Shows what is stored of a server; one that isn't stored has no panel. */
  private apply(server: MediaServer) {
    const form = server.connection;
    if (form) this.savedServers.set(server.name, form);
    this.setForm(server.name, form);
  }

  private setForm(name: string, form: MediaServerConnection | null) {
    const { [name]: _, ...others } = this.forms();
    this.forms.set(form ? { ...others, [name]: form } : others);
  }

  protected addMapping(list: PathMapping[]) { list.push({ from: '', to: '' }); }

  protected removeMapping(list: PathMapping[], index: number) { list.splice(index, 1); }

  /** Adds the panel of the server picked in the dropdown. */
  protected add(event: Event) {
    const select = event.target as HTMLSelectElement;
    const server = this.available().find(s => s.name === select.value);
    select.value = '';
    if (!server) return;
    const form = blank(server);
    this.savedServers.set(server.name, form);
    this.setForm(server.name, form);
  }

  /** Removes a server and its stored settings after confirmation, so Krakarr stops talking to it. */
  async remove(server: MediaServer) {
    if (this.removing() || !(await this.dialogs.confirm(`Remove ${server.displayName}? Its settings are cleared and Krakarr stops talking to it.`, { okLabel: 'Remove', danger: true }))) return;
    if (server.connection) {
      this.removing.set(server.name);
      try {
        await this.api.removeMediaServer(server.name);
        this.toasts.success(`${server.displayName} removed`);
      } catch (e) {
        this.toasts.error(errorMessage(e));
        return;
      } finally {
        this.removing.set(null);
      }
    }
    this.setForm(server.name, null);
    // Without its plugin there is nothing left of it to add again.
    this.servers.update(list => list.filter(s => s.available || s.name !== server.name).map(s => (s.name === server.name ? { ...s, connection: null } : s)));
    this.results.update(r => ({ ...r, [server.name]: undefined }));
    this.accounts.update(a => ({ ...a, [server.name]: undefined }));
    this.unsaved.check();
  }

  /** Saves the servers that were added or edited, one after the other so that what was saved is known when one is refused. */
  async save() {
    if (this.saving()) return;
    this.saving.set(true);
    try {
      for (const server of this.inUse().filter(s => s.available && (!s.connection || this.changed(s)))) {
        const saved = await this.api.saveMediaServer(server.name, this.forms()[server.name]);
        this.servers.update(list => list.map(s => (s.name === saved.name ? saved : s)));
        this.apply(saved);
      }
      const watched = await this.api.saveSettings('watched', this.watched());
      this.watched.set({ ...defaultWatched(), ...watched });
      this.watchedFeature.enabled.set(this.watched().enabled);
      this.savedWatched.set('watched', this.watched());
      this.toasts.success('Settings saved');
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.saving.set(false);
      this.unsaved.check();
    }
  }

  async test(server: MediaServer) {
    this.testing.set(server.name);
    let result: MediaServerTestResult;
    try {
      result = await this.api.testMediaServer(server.name, this.forms()[server.name]);
    } catch (e) {
      result = { success: false, message: errorMessage(e) };
    } finally {
      this.testing.set(null);
    }
    this.results.update(r => ({ ...r, [server.name]: result }));
  }

  protected resultText(server: MediaServer, result: MediaServerTestResult): string {
    if (!result.success) return result.message ?? 'The test failed';
    const connected = ['Connected to', result.serverName || server.displayName, result.version].filter(Boolean).join(' ');
    return result.message ? `${connected}. ${result.message}` : connected;
  }

  /** Lists the server's accounts for the picker; `quiet` keeps a failure out of sight (page load). */
  async loadAccounts(server: MediaServer, quiet = false) {
    this.loadingAccounts.set(server.name);
    let error: string | undefined;
    try {
      const users = await this.api.mediaServerUsers(server.name, this.forms()[server.name]);
      this.accounts.update(a => ({ ...a, [server.name]: users }));
    } catch (e) {
      if (!quiet) error = errorMessage(e);
    } finally {
      this.loadingAccounts.set(null);
    }
    this.accountsError.update(errors => ({ ...errors, [server.name]: error }));
  }

  /** Accounts to offer, keeping the chosen one even before the list is loaded (shown by its id). */
  protected accountOptions(server: MediaServer, selected: string | null | undefined): MediaServerUser[] {
    const users = this.accounts()[server.name] ?? [];
    return selected && !users.some(u => u.id === selected) ? [{ id: selected, name: null }, ...users] : users;
  }
}
