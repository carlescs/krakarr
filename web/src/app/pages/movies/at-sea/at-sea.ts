import { Component, computed, effect, inject, input, output, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { Api } from '../../../core/api';
import { Events } from '../../../core/events';
import { formatDuration } from '../../../core/format';
import { MovieListItem } from '../../../core/models';
import { Poster } from '../../../shared/poster/poster';

/** Most movies shown; the rest are one click away. */
export const AT_SEA_MAX = 6;

/** The movies still on their way to the library: the ones downloading, then the ones Krakarr is looking for. */
@Component({
  selector: 'kr-at-sea',
  imports: [RouterLink, Poster],
  templateUrl: './at-sea.html',
  styleUrl: './at-sea.scss',
  host: { class: 'block' },
})
export class AtSea {
  private readonly api = inject(Api);
  private readonly downloads = inject(Events).downloads;
  readonly library = input<number>();
  /** The movies are fetched again when this changes. */
  readonly version = input<string>('');
  readonly showMissing = output();

  protected readonly movies = signal<MovieListItem[]>([]);
  protected readonly missingTotal = signal(0);
  protected readonly items = computed(() => this.movies().map(m => ({ movie: m, lines: this.lines(m) })));

  constructor() {
    effect(onCleanup => {
      const library = this.library();
      this.version();
      let stale = false;
      onCleanup(() => (stale = true));
      const page = (filter: 'downloading' | 'missing') => this.api.movies({ filter, library, page: 1, pageSize: AT_SEA_MAX * 2 });
      Promise.all([page('downloading'), page('missing')]).then(([downloading, missing]) => {
        if (stale) return;
        const first = downloading.items.filter(m => !m.hasFile);
        const ids = new Set(first.map(m => m.id));
        this.movies.set([...first, ...missing.items.filter(m => !ids.has(m.id))].slice(0, AT_SEA_MAX));
        this.missingTotal.set(missing.total);
      }).catch(() => { /* The list below shows the same movies. */ });
    });
  }

  private lines(m: MovieListItem): string[] {
    const d = this.downloads().find(x => x.movieId === m.id && !x.imported);
    const progress = d?.progress ?? m.downloadProgress;
    if (progress == null) return ['Missing', 'Looking for a release'];
    const left = d?.state === 'Downloading' && d.etaSeconds != null ? `${formatDuration(d.etaSeconds)} left` : null;
    return [`${Math.round(progress)}% downloaded`, ...(left ? [left] : [])];
  }
}
