import { NgTemplateOutlet } from '@angular/common';
import { Component, TemplateRef, contentChild, input, signal } from '@angular/core';
import { Modal } from '../modal/modal';

/**
 * A list's filters and view controls. They sit in the toolbar on wider screens; phones get a "Filters" button that opens
 * them in a sheet, so the list starts higher up. Project them as `<ng-template let-close>…</ng-template>`; `close()`
 * closes the sheet, for a control that is done once pressed.
 */
@Component({
  selector: 'kr-list-filters',
  imports: [NgTemplateOutlet, Modal],
  host: { class: 'contents' },
  templateUrl: './list-filters.html',
  styleUrl: './list-filters.scss',
})
export class ListFilters {
  /** How many filters are on, for the badge on the button. */
  readonly active = input(0);
  protected readonly content = contentChild.required(TemplateRef);
  protected readonly open = signal(false);
  protected readonly context = { $implicit: () => this.open.set(false) };
}
