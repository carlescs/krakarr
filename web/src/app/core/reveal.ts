import { DestroyRef, Signal, effect, inject, signal, untracked } from '@angular/core';

/** How long items keep `kr-reveal` (styles.css) after new results arrive: long enough for the staggered entrance. */
export const REVEAL_MS = 900;

/**
 * True for `REVEAL_MS` each time `source` changes, e.g. a list's query revision. Virtual lists reuse their rows, so
 * their items bind `kr-reveal` to this to play the entrance animation when a filter or search brings new results.
 * Call it in an injection context.
 */
export function revealOn(source: Signal<unknown>): Signal<boolean> {
  const revealing = signal(false);
  let last = untracked(source);
  let timer: ReturnType<typeof setTimeout> | undefined;
  effect(() => {
    const value = source();
    if (Object.is(value, last)) return;
    last = value;
    revealing.set(true);
    clearTimeout(timer);
    timer = setTimeout(() => revealing.set(false), REVEAL_MS);
  });
  inject(DestroyRef).onDestroy(() => clearTimeout(timer));
  return revealing.asReadonly();
}
