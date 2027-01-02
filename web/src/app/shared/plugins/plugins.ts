import { Component, OnInit, inject, input, output, signal } from '@angular/core';
import { Api, errorMessage } from '../../core/api';
import { Plugin, PluginList } from '../../core/models';
import { Toasts } from '../../core/toast';

/** The plugins of one kind, bundled or added as DLLs on the server: loading and unloading them. */
@Component({
  selector: 'kr-plugins',
  templateUrl: './plugins.html',
  styleUrl: './plugins.scss',
})
export class Plugins implements OnInit {
  private readonly api = inject(Api);
  private readonly toasts = inject(Toasts);

  /** What the plugins are for, as the API names it. */
  readonly kind = input.required<string>();

  /** Title of the card, for pages that list several kinds. */
  readonly heading = input('Plugins');

  /** Plugins were loaded or unloaded, so there may be other providers now. */
  readonly changed = output<void>();

  protected readonly list = signal<PluginList | null>(null);
  protected readonly error = signal<string | null>(null);
  /** A scan, load or unload is in flight. */
  protected readonly busy = signal(false);

  async ngOnInit() {
    try {
      this.list.set(await this.api.plugins(this.kind()));
    } catch (e) {
      this.error.set(errorMessage(e));
    }
  }

  /** Bundled ones are all named Krakarr.Kind.Something. */
  protected name(plugin: Plugin) { return plugin.bundled ? plugin.id.replace(/^Krakarr\.\w+\./, '') : plugin.id; }

  protected scan() { return this.update(() => this.api.scanPlugins(this.kind())); }
  protected load(plugin: Plugin) { return this.update(() => this.api.loadPlugin(this.kind(), plugin.id)); }
  protected unload(plugin: Plugin) { return this.update(() => this.api.unloadPlugin(this.kind(), plugin.id)); }

  private async update(request: () => Promise<PluginList>) {
    this.busy.set(true);
    try {
      this.list.set(await request());
      this.error.set(null);
      this.changed.emit();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.busy.set(false);
    }
  }
}
