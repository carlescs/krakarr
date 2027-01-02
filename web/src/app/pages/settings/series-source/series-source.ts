import { Component, OnInit, inject, input, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Api, errorMessage } from '../../../core/api';
import { MetadataSettings, SeriesSource } from '../../../core/models';
import { PluginFields } from '../../../shared/plugin-fields/plugin-fields';

/** Built into Krakarr; its key is a setting of its own, as movies need it too. */
const TMDB: SeriesSource = { name: 'tmdb', displayName: 'TMDB', available: true, fields: [] };

/** Where series come from, and the fields the source's plugin asks for. Edits `settings` in place; the settings page saves them. */
@Component({
  selector: 'kr-series-source-settings',
  imports: [FormsModule, PluginFields],
  templateUrl: './series-source.html',
  styleUrl: './series-source.scss',
  host: { class: 'block space-y-4' },
})
export class SeriesSourceForm implements OnInit {
  private readonly api = inject(Api);

  readonly settings = input.required<MetadataSettings>();

  protected readonly sources = signal<SeriesSource[]>([TMDB]);
  protected readonly error = signal<string | null>(null);

  ngOnInit() { return this.load(); }

  /** Gets the sources there are, also after plugins were loaded or unloaded. */
  async load() {
    try {
      this.sources.set(await this.api.seriesSources());
      this.error.set(null);
    } catch (e) {
      this.error.set(errorMessage(e));
    }
  }

  /** Not a signal, as the settings are edited in place. */
  protected selected() { return this.sources().find(s => s.name === this.settings().seriesSource); }

  protected select(name: string) {
    const { seriesSources, seriesSource: left } = this.settings();
    const entered = Object.values(seriesSources[left] ?? {}).some(v => v !== null && v !== undefined && v !== '');
    if (!entered) delete seriesSources[left]; // it was only looked at, so nothing changed
    this.settings().seriesSource = name;
    if (name !== TMDB.name) seriesSources[name] ??= {};
  }
}
