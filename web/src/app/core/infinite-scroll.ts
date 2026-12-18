import { DestroyRef, Directive, ElementRef, afterRenderEffect, inject, input, output } from '@angular/core';

/**
 * Put on an element after the last item of a list that loads more as it scrolls: emits `krScrollEnd` when the element
 * comes within `margin` of the viewport. An observer only reports changes, so the element is observed afresh whenever
 * `krScrollEndKey` changes (pass the number of items shown): a page too short to fill the screen then asks for the next.
 * Without `IntersectionObserver` (jsdom) the end counts as always in view.
 */
@Directive({ selector: '[krScrollEnd]' })
export class KrScrollEnd {
  /** Changes when items were added; observing restarts so an end still in view asks again. */
  readonly krScrollEndKey = input<unknown>();
  /** How close to the viewport, in CSS margin syntax, counts as reached. */
  readonly margin = input('600px');
  readonly krScrollEnd = output<void>();

  constructor() {
    const element = inject<ElementRef<HTMLElement>>(ElementRef).nativeElement;
    let observer: IntersectionObserver | null = null;
    let margin: string | null = null;
    inject(DestroyRef).onDestroy(() => observer?.disconnect());

    afterRenderEffect(() => {
      this.krScrollEndKey();
      if (typeof IntersectionObserver === 'undefined') {
        this.krScrollEnd.emit();
        return;
      }
      if (!observer || margin !== this.margin()) {
        observer?.disconnect();
        margin = this.margin();
        observer = new IntersectionObserver(entries => {
          if (entries.some(e => e.isIntersecting)) this.krScrollEnd.emit();
        }, { rootMargin: margin });
      } else {
        observer.unobserve(element);
      }
      observer.observe(element);
    });
  }
}
