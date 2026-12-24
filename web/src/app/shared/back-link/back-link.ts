import { Location } from '@angular/common';
import { Component, computed, inject, input } from '@angular/core';
import { BackNavigation } from '../../core/back-navigation';

/**
 * "‹ Movies" above a page that belongs to another one. Coming from there it goes back, so a list keeps its filters and
 * scroll position. Hidden on phones, whose top bar has a back button.
 */
@Component({
  selector: 'kr-back-link',
  host: { class: 'max-lg:hidden' },
  templateUrl: './back-link.html',
  styleUrl: './back-link.scss',
})
export class BackLink {
  private readonly back = inject(BackNavigation);
  private readonly location = inject(Location);
  /** Path of the page, without query params. */
  readonly to = input.required<string>();
  readonly label = input.required<string>();
  protected readonly href = computed(() => this.location.prepareExternalUrl(this.to()));

  protected open(event: MouseEvent) {
    if (event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return; // New tab or window.
    event.preventDefault();
    this.back.to(this.to());
  }
}
