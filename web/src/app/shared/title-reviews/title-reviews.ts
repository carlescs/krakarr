import { DatePipe } from '@angular/common';
import { Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { Api, errorMessage } from '../../core/api';
import { TitleReview } from '../../core/models';
import { Overview } from '../overview/overview';

/** Reviews shown before "Show all". */
const COLLAPSED = 3;

/** TMDB users' reviews of a movie or show. Renders nothing when there are none. */
@Component({
  selector: 'kr-title-reviews',
  imports: [DatePipe, Overview],
  templateUrl: './title-reviews.html',
  styleUrl: './title-reviews.scss',
  host: { class: 'block mt-8' },
})
export class TitleReviews {
  private readonly api = inject(Api);

  readonly kind = input.required<'movie' | 'series'>();
  /** Local library id, or the TMDB id when source is 'tmdb'. */
  readonly id = input.required<number>();
  readonly source = input<'library' | 'tmdb'>('library');

  protected readonly reviews = signal<TitleReview[]>([]);
  protected readonly error = signal<string | null>(null);
  protected readonly showAll = signal(false);
  protected readonly shown = computed(() => this.showAll() ? this.reviews() : this.reviews().slice(0, COLLAPSED));
  protected readonly collapsible = computed(() => this.reviews().length > COLLAPSED);

  /** Counts loads, so a slow answer for a previous title is dropped. */
  private loads = 0;

  constructor() {
    effect(() => {
      const kind = this.kind(), id = this.id(), source = this.source();
      untracked(() => this.load(kind, id, source));
    });
  }

  private async load(kind: 'movie' | 'series', id: number, source: 'library' | 'tmdb') {
    const load = ++this.loads;
    this.reviews.set([]);
    this.error.set(null);
    this.showAll.set(false);
    try {
      const reviews = await this.fetch(kind, id, source);
      if (load === this.loads) this.reviews.set(reviews);
    } catch (e) {
      // A missing TMDB key is reported in Settings; hide the section rather than nag on every detail page.
      const message = errorMessage(e);
      if (load === this.loads) this.error.set(message.includes('API key') ? null : message);
    }
  }

  private fetch(kind: 'movie' | 'series', id: number, source: 'library' | 'tmdb'): Promise<TitleReview[]> {
    if (source === 'tmdb') return kind === 'movie' ? this.api.tmdbMovieReviews(id) : this.api.tmdbSeriesReviews(id);
    return kind === 'movie' ? this.api.movieReviews(id) : this.api.seriesReviews(id);
  }
}
