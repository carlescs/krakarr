import { Component, ElementRef, Injector, afterNextRender, inject, input, signal, viewChild } from '@angular/core';

/**
 * A "⋯" button that opens a small popover with secondary actions. Project the items as
 * `<a class="menu-item">` or `<button class="menu-item">`; clicking one closes the menu.
 * Opening it moves the focus to the first item; the arrow keys, Home and End walk the items and Escape goes back to the button.
 */
@Component({
  selector: 'kr-more-menu',
  host: {
    class: 'relative inline-block',
    '(document:click)': 'onDocumentClick($event)',
    '(keydown)': 'onKeydown($event)',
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
  private readonly injector = inject(Injector);
  private readonly button = viewChild.required<ElementRef<HTMLButtonElement>>('button');

  protected toggle() {
    if (!this.open()) {
      // Grow towards the side with more room, so a button near the left edge of a narrow
      // screen doesn't push the popover off-screen.
      const rect = this.host.nativeElement.getBoundingClientRect();
      this.alignStart.set(rect.left + rect.width / 2 < window.innerWidth / 2);
      afterNextRender(() => this.items()[0]?.focus({ preventScroll: true }), { injector: this.injector });
    }
    this.open.set(!this.open());
  }

  /** An item was clicked. The button takes the focus before the item goes away, so a dialog it opens can give it back. */
  protected close() {
    this.open.set(false);
    this.button().nativeElement.focus({ preventScroll: true });
  }

  protected onKeydown(event: KeyboardEvent) {
    if (!this.open()) return;
    if (event.key === 'Tab') {
      this.close(); // Tab then moves on from the button.
      return;
    }
    if (event.key === 'Escape') {
      event.stopPropagation(); // Closes the menu only, not a dialog around it.
      this.close();
      return;
    }
    const items = this.items();
    const at = items.indexOf(document.activeElement as HTMLElement);
    const targets: Record<string, number> = {
      ArrowDown: (at + 1) % items.length, ArrowUp: at <= 0 ? items.length - 1 : at - 1, Home: 0, End: items.length - 1,
    };
    if (!Object.hasOwn(targets, event.key)) return;
    event.preventDefault();
    items[targets[event.key]]?.focus();
  }

  private items(): HTMLElement[] {
    return [...this.host.nativeElement.querySelectorAll<HTMLElement>('[role="menu"] :is(a[href], button:not(:disabled))')];
  }

  protected onDocumentClick(event: MouseEvent) {
    if (this.open() && !this.host.nativeElement.contains(event.target as Node)) this.open.set(false);
  }
}
