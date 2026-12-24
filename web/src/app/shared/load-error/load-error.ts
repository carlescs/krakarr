import { HttpErrorResponse } from '@angular/common/http';
import { Component, computed, input, output } from '@angular/core';
import { RouterLink } from '@angular/router';
import { errorMessage } from '../../core/api';

/** Shown in place of a title's page when it doesn't exist (deleted, wrong link) or couldn't be loaded. */
@Component({
  selector: 'kr-load-error',
  imports: [RouterLink],
  templateUrl: './load-error.html',
  styleUrl: './load-error.scss',
})
export class LoadError {
  /** What failed to load, as in "Movie not found". */
  readonly what = input.required<string>();
  readonly error = input.required<unknown>();
  /** Where the list of these titles is. */
  readonly backLink = input.required<string>();
  readonly backLabel = input.required<string>();
  readonly retry = output<void>();

  protected readonly notFound = computed(() => {
    const e = this.error();
    return e instanceof HttpErrorResponse && e.status === 404;
  });
  protected readonly message = computed(() => errorMessage(this.error()));
}
