import { Component, OnInit, inject, output, signal } from '@angular/core';
import { Api, errorMessage } from '../../../core/api';
import { SubtitlePlugin, SubtitlePluginList } from '../../../core/models';
import { Toasts } from '../../../core/toast';

/** The plugins subtitle providers come from, bundled or added as DLLs on the server: loading and unloading them. */
@Component({
  selector: 'kr-subtitle-plugins',
  templateUrl: './subtitle-plugins.html',
  styleUrl: './subtitle-plugins.scss',
})
export class SubtitlePlugins implements OnInit {
  private readonly api = inject(Api);
  private readonly toasts = inject(Toasts);

  /** Plugins were loaded or unloaded, so there may be other providers now. */
  readonly changed = output<void>();

  protected readonly list = signal<SubtitlePluginList | null>(null);
  protected readonly error = signal<string | null>(null);
  /** A scan, load or unload is in flight. */
  protected readonly busy = signal(false);

  async ngOnInit() {
    try {
      this.list.set(await this.api.subtitlePlugins());
    } catch (e) {
      this.error.set(errorMessage(e));
    }
  }

  /** Bundled ones are all named Krakarr.Subtitles.Something. */
  protected name(plugin: SubtitlePlugin) { return plugin.bundled ? plugin.id.replace('Krakarr.Subtitles.', '') : plugin.id; }

  protected scan() { return this.update(() => this.api.scanSubtitlePlugins()); }
  protected load(plugin: SubtitlePlugin) { return this.update(() => this.api.loadSubtitlePlugin(plugin.id)); }
  protected unload(plugin: SubtitlePlugin) { return this.update(() => this.api.unloadSubtitlePlugin(plugin.id)); }

  private async update(request: () => Promise<SubtitlePluginList>) {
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
