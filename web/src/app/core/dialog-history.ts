import { DestroyRef, Injectable, inject } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { NavigationCancel, NavigationEnd, NavigationError, NavigationSkipped, NavigationStart, Router } from '@angular/router';

/** History state key holding how many dialogs were open at that entry. */
const LEVEL = 'krDialog';

interface Entry { close: () => void; closing: boolean }

/**
 * Gives each open dialog its own browser history entry (same URL), so the back
 * button or gesture closes the topmost dialog instead of leaving the page.
 * A dialog closed any other way takes its entry back off the history.
 */
@Injectable({ providedIn: 'root' })
export class DialogHistory {
  private readonly router = inject(Router);
  private readonly entries: Entry[] = [];
  private traversing = false;
  private syncQueued = false;
  private replacedEntry = false;

  constructor() {
    const onPop = () => this.popped();
    window.addEventListener('popstate', onPop);
    inject(DestroyRef).onDestroy(() => window.removeEventListener('popstate', onPop));

    this.router.events.pipe(takeUntilDestroyed()).subscribe(e => {
      if (e instanceof NavigationStart) {
        // A link or redirect followed from a dialog: the new page takes the dialog's entry, so back
        // returns to where the dialog was opened instead of to that page with the dialog gone.
        const extras = this.router.currentNavigation()?.extras;
        if (e.navigationTrigger === 'imperative' && this.level() > 0 && extras) {
          extras.replaceUrl = true;
          this.replacedEntry = true;
        }
      } else if (e instanceof NavigationEnd || e instanceof NavigationCancel || e instanceof NavigationError || e instanceof NavigationSkipped) {
        // Dialogs that outlived the navigation (e.g. a query parameter change) get their entries back.
        if (this.replacedEntry) {
          this.replacedEntry = false;
          queueMicrotask(() => this.restoreEntries());
        }
      }
    });
  }

  /** Adds a history entry for a dialog that just opened; `close` runs when the user goes back past it. Returns the cleanup to call when it is gone. */
  register(close: () => void): () => void {
    const entry: Entry = { close, closing: false };
    const level = this.entries.push(entry);
    const state = { ...history.state, [LEVEL]: level };
    // Reuse an entry left over at this level (a dialog swapped for another in one go, or a reload), rather than stacking another.
    if (this.level() >= level) history.replaceState(state, '');
    else history.pushState(state, '');
    return () => {
      const i = this.entries.indexOf(entry);
      if (i >= 0) this.entries.splice(i, 1);
      this.queueSync();
    };
  }

  private level(): number {
    const level = (history.state as Record<string, unknown> | null)?.[LEVEL];
    return typeof level === 'number' ? level : 0;
  }

  private active(): number {
    return this.entries.filter(e => !e.closing).length;
  }

  private popped() {
    this.traversing = false;
    const level = this.level();
    // Back past one or more dialogs: close them, topmost first (each only once).
    const open = this.entries.filter(e => !e.closing);
    for (let i = open.length; i > level; i--) {
      open[i - 1].closing = true;
      open[i - 1].close();
    }
    // Forward onto an entry whose dialog is gone: step back off it.
    if (level > open.length) this.queueSync();
  }

  /** Batches the dialogs closed in one change detection pass into a single history step. */
  private queueSync() {
    if (this.syncQueued) return;
    this.syncQueued = true;
    queueMicrotask(() => {
      this.syncQueued = false;
      const extra = this.level() - this.active();
      if (extra > 0 && !this.traversing) {
        this.traversing = true;
        history.go(-extra);
      }
    });
  }

  private restoreEntries() {
    for (let level = this.level() + 1; level <= this.active(); level++) history.pushState({ ...history.state, [LEVEL]: level }, '');
  }
}
