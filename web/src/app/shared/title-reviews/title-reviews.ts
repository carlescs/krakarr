import { Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { RouterLink } from '@angular/router';
import { Api, errorMessage } from '../../core/api';
import { TitleReview } from '../../core/models';
import { ReviewKind, ReviewSource, loadReviews, reviewsPath } from '../../core/reviews';
import { ReviewCard } from '../review-card/review-card';

/** Reviews shown here; the reviews page has them all. */
const SHOWN = 3;

/** The first TMDB reviews of a movie or show, linking to the page with all of them. Renders nothing when there are none. */
@Component({
  selector: 'kr-title-reviews',
  imports: [RouterLink, ReviewCard],
  templateUrl: './title-reviews.html',
  styleUrl: './title-reviews.scss',
  host: { class: 'block mt-8' },
})
export class TitleReviews {
  private readonly api = inject(Api);

  readonly kind = input.required<ReviewKind>();
  /** Local library id, or the TMDB id when source is 'tmdb'. */
  readonly id = input.required<number>();
  readonly source = input<ReviewSource>('library');

  protected readonly reviews = signal<TitleReview[]>([]);
  protected readonly error = signal<string | null>(null);
  protected readonly shown = computed(() => this.reviews().slice(0, SHOWN));
  protected readonly page = computed(() => reviewsPath(this.kind(), this.id(), this.source()));

  /** Counts loads, so a slow answer for a previous title is dropped. */
  private loads = 0;

  constructor() {
    effect(() => {
      const kind = this.kind(), id = this.id(), source = this.source();
      untracked(() => this.load(kind, id, source));
    });
  }

  private async load(kind: ReviewKind, id: number, source: ReviewSource) {
    const load = ++this.loads;
    this.reviews.set([]);
    this.error.set(null);
    try {
      const reviews = await loadReviews(this.api, kind, id, source);
      if (load === this.loads) this.reviews.set(reviews);
    } catch (e) {
      // A missing TMDB key is reported in Settings; hide the section rather than nag on every detail page.
      const message = errorMessage(e);
      if (load === this.loads) this.error.set(message.includes('API key') ? null : message);
    }
  }
}
