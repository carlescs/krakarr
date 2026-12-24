import { Injectable, inject, signal } from '@angular/core';
import { Title } from '@angular/platform-browser';
import { RouterStateSnapshot, TitleStrategy } from '@angular/router';
import { routePath } from './page-transition';

const SUFFIX = ' · Krakarr';

/**
 * The name of the open page, shown in the browser tab and in the phone's top bar. It starts as the route's title; pages
 * about one thing (a movie, a person) `set` its name once they know it, which lasts until another page opens.
 */
@Injectable({ providedIn: 'root' })
export class PageTitle extends TitleStrategy {
  private readonly browserTitle = inject(Title);
  private readonly current = signal('');
  readonly name = this.current.asReadonly();
  private path: string | null = null;

  set(name: string) {
    this.current.set(name);
    this.browserTitle.setTitle(name + SUFFIX);
  }

  override updateTitle(snapshot: RouterStateSnapshot) {
    const path = routePath(snapshot.root);
    if (path === this.path) return; // Only query params changed: the page's own name still holds.
    this.path = path;
    const title = this.buildTitle(snapshot);
    if (title !== undefined) this.set(title.replace(SUFFIX, ''));
  }
}
