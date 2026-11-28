import { Component, computed, input, output } from '@angular/core';

/**
 * Previous/next buttons and "Page x of y" for a list paged on the server. Hidden when everything fits on one page.
 * `pageChange` emits the page to load, already clamped to the valid range.
 */
@Component({
  selector: 'kr-pager',
  templateUrl: './pager.html',
  styleUrl: './pager.scss',
})
export class Pager {
  readonly page = input.required<number>();
  readonly total = input.required<number>();
  readonly pageSize = input.required<number>();
  readonly disabled = input(false);
  readonly pageChange = output<number>();

  protected readonly pages = computed(() => Math.max(1, Math.ceil(this.total() / this.pageSize())));

  protected go(page: number) {
    const next = Math.min(Math.max(page, 1), this.pages());
    if (next !== this.page()) this.pageChange.emit(next);
  }
}
