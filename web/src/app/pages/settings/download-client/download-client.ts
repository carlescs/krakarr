import { Component, OnInit, computed, inject, input, linkedSignal, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Api, errorMessage } from '../../../core/api';
import { DownloadClient, DownloadClientConnection, DownloadClientSettings, DownloadClientTestResult } from '../../../core/models';
import { PluginFields } from '../../../shared/plugin-fields/plugin-fields';
import { Plugins } from '../../../shared/plugins/plugins';

/** The client built into Krakarr, which isn't a plugin. */
const EMBEDDED = 'embedded';

const blank = (): DownloadClientConnection => ({ settings: {} });

function isBlank(connection: DownloadClientConnection) {
  const { settings, ...rest } = connection;
  return [...Object.values(settings), ...Object.values(rest)].every(v => v === null || v === undefined || v === '');
}

/**
 * Which client downloads torrents, and the settings of the clients: the built-in one's, or the fields the selected client's
 * plugin asks for with what Krakarr does for any client (category, save path, path mapping). Edits `settings` in place; the
 * settings page saves them.
 */
@Component({
  selector: 'kr-download-client-settings',
  imports: [FormsModule, PluginFields, Plugins],
  templateUrl: './download-client.html',
  styleUrl: './download-client.scss',
})
export class DownloadClientForm implements OnInit {
  private readonly api = inject(Api);

  readonly settings = input.required<DownloadClientSettings>();
  /** Where the built-in client downloads to unless told otherwise. */
  readonly defaultDirectory = input<string>();

  protected readonly embedded = EMBEDDED;
  protected readonly clients = signal<DownloadClient[]>([]);
  protected readonly error = signal<string | null>(null);
  protected readonly testing = signal(false);
  /** Of the settings shown: gone when they are put back or another client is selected. */
  protected readonly result = linkedSignal<DownloadClientSettings, DownloadClientTestResult | null>({ source: this.settings, computation: () => null });

  protected readonly options = computed(() => [
    { name: EMBEDDED, label: 'Built-in', description: 'Krakarr downloads torrents itself. Nothing else to run.' },
    ...this.clients().map(c => ({ name: c.name, label: c.displayName, description: c.available ? c.hint ?? '' : "Its plugin isn't loaded." })),
  ]);

  ngOnInit() { return this.load(); }

  /** Gets the clients there are, also after plugins were loaded or unloaded. */
  protected async load() {
    try {
      this.clients.set(await this.api.downloadClients());
      this.error.set(null);
    } catch (e) {
      this.error.set(errorMessage(e));
    }
  }

  /** The selected external client; undefined for the built-in one. Not a signal, as the settings are edited in place. */
  protected selected() { return this.clients().find(c => c.name === this.settings().client); }

  protected select(name: string) {
    const settings = this.settings();
    const left = settings.clients[settings.client];
    if (left && isBlank(left)) delete settings.clients[settings.client]; // nothing was entered, so nothing changed
    settings.client = name;
    if (name !== EMBEDDED) settings.clients[name] ??= blank();
    this.result.set(null);
  }

  /** True for an http:// URL to another host, where the credentials sent with each request can be read on the way. */
  protected sendsSecretsInClear(client: DownloadClient, connection: DownloadClientConnection) {
    return client.fields.filter(f => f.type === 'Url').some(f => {
      const url = connection.settings[f.key];
      if (typeof url !== 'string' || !URL.canParse(url)) return false;
      const { protocol, hostname } = new URL(url);
      return protocol === 'http:' && !/^(localhost|127(\.\d+){3}|\[::1\])$/.test(hostname);
    });
  }

  protected async test() {
    this.testing.set(true);
    try {
      this.result.set(await this.api.testDownloadClient(this.settings()));
    } catch (e) {
      this.result.set({ success: false, message: errorMessage(e) });
    } finally {
      this.testing.set(false);
    }
  }
}
