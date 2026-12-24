import { Component, computed, effect, inject, input, numberAttribute } from '@angular/core';
import { Title } from '@angular/platform-browser';
import { RouterLink } from '@angular/router';
import { Libraries } from '../../core/libraries';
import { MovieListPage } from '../movies/movie-list/movie-list';
import { SeriesListPage } from '../series/series-list/series-list';

/** A library's list (route /library/:libraryId): the movie or series list scoped to that library. */
@Component({
  selector: 'kr-library-page',
  imports: [RouterLink, MovieListPage, SeriesListPage],
  templateUrl: './library.html',
  styleUrl: './library.scss',
})
export class LibraryPage {
  private readonly libraries = inject(Libraries);
  /** From the route. */
  readonly libraryId = input.required({ transform: numberAttribute });

  protected readonly loaded = this.libraries.loaded;
  protected readonly library = computed(() => this.libraries.byId(this.libraryId()) ?? null);

  constructor() {
    this.libraries.load().catch(() => { /* Retried by the next load: a failed fetch is not cached. */ });
    const title = inject(Title);
    effect(() => {
      const library = this.library();
      title.setTitle(`${library?.name ?? 'Library'} · Krakarr`);
      if (!library) return;
      this.libraries.browsed(library);
    });
  }
}
