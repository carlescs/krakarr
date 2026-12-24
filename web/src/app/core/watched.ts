import { Injectable, inject, signal } from '@angular/core';
import { Api } from './api';

/** Whether Krakarr asks about watched movies, which decides if the navigation lists them. */
@Injectable({ providedIn: 'root' })
export class WatchedFeature {
  private readonly api = inject(Api);
  readonly enabled = signal(false);

  async refresh() {
    try {
      this.enabled.set((await this.api.watchedEnabled()).enabled);
    } catch {
      // Keeps what it was; the page itself is still reachable from the notifications.
    }
  }
}
