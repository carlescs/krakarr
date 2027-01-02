import { Component, OnInit, computed, inject, input, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { Api } from '../../core/api';
import { MediaType, MetadataSettings } from '../../core/models';

interface SetupState { folder: boolean; metadata: boolean; indexer: boolean; }

const WORDS: Record<MediaType, { kind: string; one: string }> = {
  Movie: { kind: 'movies', one: 'movie' },
  Series: { kind: 'series', one: 'series' },
};

/** What a new installation still needs before its first title, for admins: each step links to where it is done. */
@Component({
  selector: 'kr-setup-checklist',
  imports: [RouterLink],
  host: { class: 'block' },
  templateUrl: './setup-checklist.html',
  styleUrl: './setup-checklist.scss',
})
export class SetupChecklist implements OnInit {
  private readonly api = inject(Api);
  /** The kind of library being set up; null for either. */
  readonly mediaType = input<MediaType | null>(null);
  /** Null until known: the steps show without marks. */
  protected readonly state = signal<SetupState | null>(null);

  protected readonly steps = computed(() => {
    const state = this.state();
    const type = this.mediaType();
    const words = type ? WORDS[type] : null;
    return [
      { id: 'folder', done: state?.folder ?? false, label: 'Add a root folder', detail: `Where your ${words?.kind ?? 'movies and series'} are stored.`, link: '/settings/libraries', params: null },
      { id: 'metadata', done: state?.metadata ?? false, label: 'Enter a metadata API key', detail: 'For titles, posters and release dates.', link: '/settings/metadata', params: null },
      { id: 'indexer', done: state?.indexer ?? false, label: 'Connect an indexer', detail: 'Where Krakarr looks for releases.', link: '/indexers', params: null },
      {
        id: 'title', done: false, label: `Add your first ${words?.one ?? 'title'}`,
        detail: 'Find it by name, or import the files you already have.', link: '/discover/search', params: words ? { type: words.kind } : null,
      },
    ];
  });

  /** Series can come from another source; movies always come from TMDB. */
  private async hasMetadata(type: MediaType | null, metadata: MetadataSettings) {
    if (type !== 'Series' || metadata.seriesSource === 'tmdb') return !!metadata.tmdbApiKey;
    const source = (await this.api.metadataProviders('series-sources')).find(s => s.name === metadata.seriesSource);
    const values = metadata.seriesSources[metadata.seriesSource] ?? {};
    return !!source?.available && source.fields.every(f => !f.required || !!values[f.key]);
  }

  async ngOnInit() {
    try {
      const [folders, metadata, indexers] = await Promise.all([this.api.rootFolders(), this.api.settings('metadata'), this.api.indexers()]);
      const type = this.mediaType();
      this.state.set({
        folder: folders.some(f => type === null || f.mediaType === type),
        metadata: await this.hasMetadata(type, metadata),
        indexer: indexers.length > 0,
      });
    } catch {
      // The links still help without the marks.
    }
  }
}
