import { Component, ElementRef, booleanAttribute, inject, input, output } from '@angular/core';

export interface TabItem<T extends string = string> {
  id: T;
  label: string;
  /** Tooltip. */
  title?: string;
  /** Shown after the label; null or missing for none. */
  count?: number | null;
}

/** Tabs of a page or a card. The arrow keys, Home and End move between them, so Tab reaches the whole row only once. */
@Component({
  selector: 'kr-tabs',
  host: { class: 'inline-block max-w-full' },
  templateUrl: './tabs.html',
  styleUrl: './tabs.scss',
})
export class Tabs<T extends string> {
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  readonly tabs = input.required<readonly TabItem<T>[]>();
  readonly selected = input.required<T>();
  /** What the tabs choose, for screen readers. */
  readonly label = input.required<string>();
  /** Smaller tabs, for toolbars and card headings. */
  readonly small = input(false, { transform: booleanAttribute });
  readonly selectedChange = output<T>();

  protected onKeydown(event: KeyboardEvent) {
    const tabs = this.tabs();
    const at = tabs.findIndex(t => t.id === this.selected());
    const targets: Record<string, number> = {
      ArrowRight: (at + 1) % tabs.length, ArrowLeft: (at - 1 + tabs.length) % tabs.length, Home: 0, End: tabs.length - 1,
    };
    if (!Object.hasOwn(targets, event.key)) return;
    event.preventDefault();
    const next = targets[event.key];
    this.selectedChange.emit(tabs[next].id);
    this.host.nativeElement.querySelectorAll<HTMLElement>('[role="tab"]')[next]?.focus();
  }
}
