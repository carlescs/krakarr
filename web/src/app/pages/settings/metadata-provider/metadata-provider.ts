import { Component, OnInit, inject, input, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Api, errorMessage } from '../../../core/api';
import { MetadataSettings, PluginOption } from '../../../core/models';
import { PluginFields } from '../../../shared/plugin-fields/plugin-fields';

/** By kind of plugin: the settings with the provider's name and with what was entered for each, and where the providers are listed. */
const KINDS = {
  series: { selected: 'seriesSource', values: 'seriesSources', list: 'series-sources' },
  ratings: { selected: 'ratingsProvider', values: 'ratingsProviders', list: 'ratings-providers' },
  scenemapping: { selected: 'sceneMappingProvider', values: 'sceneMappingProviders', list: 'scene-mapping-providers' },
} as const;

/** Chooses the provider of one kind of metadata, with the fields its plugin asks for. Edits `settings` in place; the settings page saves them. */
@Component({
  selector: 'kr-metadata-provider',
  imports: [FormsModule, PluginFields],
  templateUrl: './metadata-provider.html',
  styleUrl: './metadata-provider.scss',
  host: { class: 'block space-y-4' },
})
export class MetadataProvider implements OnInit {
  private readonly api = inject(Api);

  readonly settings = input.required<MetadataSettings>();
  readonly kind = input.required<keyof typeof KINDS>();
  readonly label = input.required<string>();
  /** What doesn't work while the selected provider's plugin isn't loaded. */
  readonly unavailable = input.required<string>();

  protected readonly options = signal<PluginOption[]>([]);
  protected readonly error = signal<string | null>(null);

  ngOnInit() { return this.load(); }

  /** Gets the providers there are, also after plugins were loaded or unloaded. */
  async load() {
    try {
      this.options.set(await this.api.metadataProviders(KINDS[this.kind()].list));
      this.error.set(null);
    } catch (e) {
      this.error.set(errorMessage(e));
      const name = this.name();
      if (this.options().length === 0) this.options.set([{ name, displayName: name || 'Off', available: true, builtIn: true, fields: [] }]);
    }
  }

  // Not signals, as the settings are edited in place.
  protected name() { return this.settings()[KINDS[this.kind()].selected]; }
  protected values() { return this.settings()[KINDS[this.kind()].values]; }
  protected selected() { return this.options().find(o => o.name === this.name()); }

  protected select(name: string) {
    const values = this.values();
    const left = this.name();
    const entered = Object.values(values[left] ?? {}).some(v => v !== null && v !== undefined && v !== '');
    if (!entered) delete values[left]; // it was only looked at, so nothing changed
    this.settings()[KINDS[this.kind()].selected] = name;
    if (!this.selected()?.builtIn) values[name] ??= {};
  }
}
