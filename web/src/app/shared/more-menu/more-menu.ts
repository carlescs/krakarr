import { Component, ElementRef, inject, input, signal } from '@angular/core';

/**
 * A "⋯" button that opens a small popover with secondary actions. Project the items as
 * `<a class="menu-item">` or `<button class="menu-item">`; clicking one closes the menu.
 */
@Component({
  selector: 'kr-more-menu',
  host: {
    class: 'relative inline-block',
    '(document:click)': 'onDocumentClick($event)',
    '(document:keydown.escape)': 'open.set(false)',
  },
  templateUrl: './more-menu.html',
  styleUrl: './more-menu.scss',
})
export class MoreMenu {
  readonly label = input('More actions');
  /** Open above the button, for menus near the bottom of the screen (modal footers). */
  readonly up = input(false);
  protected readonly open = signal(false);
  /** Anchor the popover to the button's left edge (it grows rightwards) instead of its right edge. */
  protected readonly alignStart = signal(false);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);

  protected toggle() {
    if (!this.open()) {
      // Grow towards the side with more room, so a button near the left edge of a narrow
      // screen doesn't push the popover off-screen.
      const rect = this.host.nativeElement.getBoundingClientRect();
      this.alignStart.set(rect.left + rect.width / 2 < window.innerWidth / 2);
    }
    this.open.set(!this.open());
  }

  protected onDocumentClick(event: MouseEvent) {
    if (this.open() && !this.host.nativeElement.contains(event.target as Node)) this.open.set(false);
  }
}
