import { DOCUMENT, Injectable, inject } from '@angular/core';
import { NavigationEnd, NavigationStart, Router } from '@angular/router';

/** How long a page gets to load enough content to scroll back to where the user was. */
const RESTORE_TIMEOUT_MS = 3000;
/** The position counts as restored once it has held this long: content arriving late can still shorten or move the page. */
const SETTLE_MS = 300;
/** Older history entries forget their position, so a long session doesn't grow the map forever. */
const MAX_POSITIONS = 50;
const USER_SCROLL_EVENTS = ['wheel', 'touchstart', 'pointerdown', 'keydown'] as const;

/**
 * Puts the window back where it was when the user goes back or forward. The router's own `scrollPositionRestoration` scrolls
 * once, before a page has loaded its list, and also jumps to the top when only query params change (filters, tabs).
 */
@Injectable({ providedIn: 'root' })
export class ScrollRestoration {
  private readonly router = inject(Router);
  private readonly document = inject(DOCUMENT);
  /** Scroll offset per history entry, keyed by the id of the navigation that last wrote it. */
  private readonly positions = new Map<number, number>();
  private entry = 0;
  private target: number | null = null;
  private path = '';
  private stopRestoring: (() => void) | null = null;

  start() {
    const window = this.document.defaultView;
    if (!window) return;
    // The browser would scroll the page being left before its position is stored. It still handles reloads.
    window.history.scrollRestoration = 'manual';
    window.addEventListener('pagehide', () => { window.history.scrollRestoration = 'auto'; });
    window.addEventListener('pageshow', () => { window.history.scrollRestoration = 'manual'; });

    this.router.events.subscribe(e => {
      if (e instanceof NavigationStart) {
        this.stopRestoring?.();
        this.remember(window.scrollY);
        const restored = e.navigationTrigger === 'popstate' ? e.restoredState?.navigationId : undefined;
        this.target = restored === undefined ? null : this.positions.get(restored) ?? null;
      } else if (e instanceof NavigationEnd) {
        this.entry = e.id;
        const path = firstSegment(e.urlAfterRedirects);
        if (this.target !== null) this.restore(window, this.target);
        // Another section starts at its top; within one (tabs, filters, the calendar's months) the page decides.
        else if (path !== this.path && window.scrollY > 0) window.scrollTo({ top: 0 });
        this.target = null;
        this.path = path;
      }
    });
  }

  private remember(offset: number) {
    this.positions.delete(this.entry);
    this.positions.set(this.entry, offset);
    if (this.positions.size > MAX_POSITIONS) this.positions.delete(this.positions.keys().next().value!);
  }

  /** Scrolls to `top` as soon as the page is tall enough, and keeps it there until it settles or the user scrolls. */
  private restore(window: Window, top: number) {
    const started = Date.now();
    let reachedAt: number | null = null;
    let frame = 0;
    const stop = () => {
      window.cancelAnimationFrame(frame);
      for (const type of USER_SCROLL_EVENTS) window.removeEventListener(type, stop);
      this.stopRestoring = null;
    };
    const step = () => {
      const now = Date.now();
      if (Math.abs(window.scrollY - top) > 1) {
        window.scrollTo({ top });
        reachedAt = null;
      } else {
        reachedAt ??= now;
      }
      if ((reachedAt !== null && now - reachedAt >= SETTLE_MS) || now - started >= RESTORE_TIMEOUT_MS) stop();
      else frame = window.requestAnimationFrame(step);
    };
    for (const type of USER_SCROLL_EVENTS) window.addEventListener(type, stop, { passive: true });
    this.stopRestoring = stop;
    step();
  }
}

function firstSegment(url: string): string {
  return url.split(/[?#]/)[0].split('/')[1] ?? '';
}
