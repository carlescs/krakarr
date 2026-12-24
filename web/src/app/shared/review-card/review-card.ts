import { DatePipe } from '@angular/common';
import { Component, computed, input } from '@angular/core';
import { TitleReview } from '../../core/models';
import { reviewAnchor } from '../../core/reviews';
import { Overview } from '../overview/overview';

/** One TMDB review: author, score, date and text. */
@Component({
  selector: 'kr-review-card',
  imports: [DatePipe, Overview],
  templateUrl: './review-card.html',
  styleUrl: './review-card.scss',
  host: { class: 'card block p-4' },
})
export class ReviewCard {
  readonly review = input.required<TitleReview>();
  /** Page with the full reviews: long text is cut short and "Show more" opens it there. Without it the text shows in full. */
  readonly fullPage = input<string | null>(null);

  protected readonly anchor = computed(() => reviewAnchor(this.review()));
}
