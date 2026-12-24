import { DOCUMENT } from '@angular/common';
import { Component, DestroyRef, Injector, afterNextRender, computed, effect, inject, input, numberAttribute, signal, untracked } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { Api, errorMessage } from '../../core/api';
import { TitleReview } from '../../core/models';
import { PageTitle } from '../../core/page-title';
import { Place } from '../../core/place';
import { ReviewKind, ReviewSource, loadReviews, reviewAnchor, titlePath } from '../../core/reviews';
import { BackLink } from '../../shared/back-link/back-link';
import { ReviewCard } from '../../shared/review-card/review-card';

interface Heading { title: string; year: number; libraryId?: number; }

/** Every review of a movie or show, in full. The URL fragment names the review to scroll to. */
@Component({
  selector: 'kr-reviews',
  imports: [BackLink, ReviewCard],
  templateUrl: './reviews.html',
  styleUrl: './reviews.scss',
})
export class ReviewsPage {
  private readonly api = inject(Api);
  private readonly pageTitle = inject(PageTitle);
  private readonly place = inject(Place);
  private readonly document = inject(DOCUMENT);
  private readonly injector = inject(Injector);

  /** Route data. */
  readonly kind = input<ReviewKind>('movie');
  readonly source = input<ReviewSource>('library');
  /** Route parameter: the library id, or the TMDB id when source is 'tmdb'. */
  readonly id = input.required({ transform: numberAttribute });

  protected readonly heading = signal<Heading | null>(null);
  /** Null while loading. */
  protected readonly reviews = signal<TitleReview[] | null>(null);
  protected readonly error = signal<string | null>(null);
  protected readonly parent = computed(() => titlePath(this.kind(), this.id(), this.source()));
  protected readonly anchor = reviewAnchor;
  protected readonly target = inject(ActivatedRoute).snapshot.fragment;
  /** Going back or forward to this page restores its scroll position instead (`ScrollRestoration`). */
  private readonly restoring = inject(Router).currentNavigation()?.trigger === 'popstate';

  /** Counts loads, so a slow answer for a previous title is dropped. */
  private loads = 0;

  constructor() {
    // The title's page is in the same section, where a navigation keeps the scroll offset: start both at their top.
    // Going back still returns to the old offset, which is restored after this.
    this.scrollToTop();
    inject(DestroyRef).onDestroy(() => this.scrollToTop());
    effect(() => {
      const kind = this.kind(), id = this.id(), source = this.source();
      untracked(() => {
        const load = ++this.loads;
        this.heading.set(null);
        this.reviews.set(null);
        this.error.set(null);
        void this.loadHeading(load, kind, id, source);
        void this.load(load, kind, id, source);
      });
    });
  }

  private async load(load: number, kind: ReviewKind, id: number, source: ReviewSource) {
    try {
      const reviews = await loadReviews(this.api, kind, id, source);
      if (load !== this.loads) return;
      this.reviews.set(reviews);
      if (this.target && !this.restoring) afterNextRender(() => this.scrollToTarget(), { injector: this.injector });
    } catch (e) {
      if (load === this.loads) this.error.set(errorMessage(e));
    }
  }

  private async loadHeading(load: number, kind: ReviewKind, id: number, source: ReviewSource) {
    // Without it the page only lacks the title's name; a real problem shows up in the reviews too.
    const heading = await this.fetchHeading(kind, id, source).catch(() => null);
    if (!heading || load !== this.loads) return;
    this.heading.set(heading);
    this.pageTitle.set(`Reviews of ${heading.title}`);
    if (heading.libraryId) this.place.setLibrary(titlePath(kind, id, source), heading.libraryId);
  }

  private async fetchHeading(kind: ReviewKind, id: number, source: ReviewSource): Promise<Heading> {
    if (source === 'library') return kind === 'movie' ? this.api.movie(id) : this.api.series(id);
    return kind === 'movie' ? (await this.api.tmdbMovie(id)).movie : (await this.api.tmdbSeries(id)).show;
  }

  private scrollToTop() {
    const window = this.document.defaultView;
    if (window && window.scrollY > 0) window.scrollTo({ top: 0 });
  }

  private scrollToTarget() {
    this.document.getElementById(this.target!)?.scrollIntoView();
  }
}
