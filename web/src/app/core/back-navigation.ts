import { Location } from '@angular/common';
import { Injectable, inject } from '@angular/core';
import { NavigationEnd, NavigationStart, Router } from '@angular/router';

/** Older history entries forget where they were opened from, so a long session doesn't grow the map forever. */
const MAX_ENTRIES = 50;

/**
 * Goes back to the page the current one was opened from, through the browser's history so that a list returns with its
 * filters and scroll position. Knows only pages of this app: after opening a link from elsewhere there is nothing to go
 * back to, and the given fallback opens instead.
 */
@Injectable({ providedIn: 'root' })
export class BackNavigation {
  private readonly router = inject(Router);
  private readonly location = inject(Location);
  /** URL each history entry was opened from, keyed by the id of the navigation that last wrote it. */
  private readonly openedFrom = new Map<number, string | null>();
  private entry: number | null = null;
  private url = '';
  private restored: number | undefined;

  /** Follows the navigations. Called at startup: a page that starts it itself would miss the navigation that opened it. */
  start() {
    this.router.events.subscribe(e => {
      if (e instanceof NavigationStart) {
        this.restored = e.navigationTrigger === 'popstate' ? e.restoredState?.navigationId : undefined;
      } else if (e instanceof NavigationEnd) {
        this.remember(e.id, this.origin(e.urlAfterRedirects));
        this.url = e.urlAfterRedirects;
      }
    });
  }

  /** Goes back in the history, or to `fallback` when the page wasn't opened from another one. */
  back(fallback: string) {
    if (this.from()) this.location.back();
    else void this.router.navigateByUrl(fallback);
  }

  /** Opens `path`: goes back when the page was opened from there, whatever its filters were. */
  to(path: string) {
    if (this.from()?.split(/[?#]/)[0] === path) this.location.back();
    else void this.router.navigateByUrl(path);
  }

  private from(): string | null {
    return this.entry === null ? null : this.openedFrom.get(this.entry) ?? null;
  }

  private origin(url: string): string | null {
    if (this.restored !== undefined) return this.openedFrom.get(this.restored) ?? null;
    // The router also replaces the entry when the URL stays the same.
    if (this.router.currentNavigation()?.extras.replaceUrl || url === this.url) return this.from();
    return this.url || null;
  }

  private remember(id: number, from: string | null) {
    this.entry = id;
    this.openedFrom.set(id, from);
    if (this.openedFrom.size > MAX_ENTRIES) this.openedFrom.delete(this.openedFrom.keys().next().value!);
  }
}
