import { Injectable, inject, signal } from '@angular/core';
import { Libraries, libraryRoute } from './libraries';

/** The end of a title's reviews page (`/movies/5/reviews`), which sits below the title's own. */
const REVIEWS = /\/reviews$/;

/**
 * Where a page sits in the navigation when its address doesn't tell: movies and series belong to the library they are
 * in, and pages about titles outside the library to Discover.
 */
@Injectable({ providedIn: 'root' })
export class Place {
  private readonly libraries = inject(Libraries);
  /** The library of the title page shown last, by that page's path. */
  private readonly title = signal<{ path: string; libraryId: number } | null>(null);

  /** Called by a title's page (`/movies/5`) once it knows the title's library. */
  setLibrary(path: string, libraryId: number) {
    this.title.set({ path, libraryId });
  }

  /** Path of the navigation entry `path` belongs to, or null when it isn't below one of them by itself. */
  sectionOf(path: string): string | null {
    path = path.replace(REVIEWS, '');
    const [, kind, rest] = /^\/(movies|series)\/(.+)$/.exec(path) ?? [];
    if (!kind) return /^\/(people|keywords)(\/|$)/.test(path) ? '/discover' : null;
    if (rest.startsWith('tmdb/')) return '/discover';
    if (/^\d+$/.test(rest)) {
      const title = this.title();
      return title?.path === path ? libraryRoute({ id: title.libraryId }) : null;
    }
    // Importing and collections aren't about one library: the first of their type stands for them.
    const library = this.libraries.first(kind === 'movies' ? 'Movie' : 'Series');
    return library ? libraryRoute(library) : null;
  }

  /** Where Back leads when `path` was opened directly, or null for the pages of the navigation itself. */
  parentOf(path: string): string | null {
    if (REVIEWS.test(path)) return path.replace(REVIEWS, '');
    const title = /^\/(movies|series)\/(?!tmdb\/)/.exec(path);
    if (title) return this.sectionOf(path) ?? `/${title[1]}`;
    if (path.startsWith('/keywords')) return '/discover/search';
    if (this.sectionOf(path) || path.startsWith('/discover/')) return '/discover';
    if (path.startsWith('/transcoding/jobs/')) return '/transcoding/history';
    return null;
  }
}
