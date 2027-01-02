import { signal } from '@angular/core';
import { MediaServerLink } from './models';

/**
 * Waits between lookups while a media server doesn't have a title yet. Krakarr asks it to rescan right after an import,
 * but the scan takes a while, so the first lookup for a fresh download usually finds nothing. About four minutes in all.
 */
export const LINK_RETRY_DELAYS = [10_000, 20_000, 40_000, 80_000, 120_000];

/**
 * The links behind the "Open in …" buttons. {@link watch} looks the title up when its file appears or changes and retries a
 * few times while a server hasn't picked the file up yet. Failures just leave the buttons hidden.
 */
export class MediaServerLinks {
  /** The servers that have the title. */
  readonly found = signal<MediaServerLink[]>([]);
  private key: string | null = null;
  private timer: ReturnType<typeof setTimeout> | undefined;

  /**
   * Looks the title up for `key` (which identifies the downloaded file; null when there is none).
   * Calls with the same key do nothing, so this can run on every reload of the page.
   */
  watch(key: string | null, fetch: () => Promise<MediaServerLink[]>) {
    if (key === this.key) return;
    this.reset();
    this.key = key;
    if (key != null) void this.lookup(key, fetch, 0);
  }

  /** Forgets the title (navigation to another one, or the page closing) and stops retrying. */
  reset() {
    clearTimeout(this.timer);
    this.key = null;
    this.found.set([]);
  }

  private async lookup(key: string, fetch: () => Promise<MediaServerLink[]>, attempt: number) {
    let links: MediaServerLink[] | null = null;
    try {
      links = await fetch();
    } catch {
      // Krakarr can't be reached: a later attempt may still work.
    }
    if (key !== this.key) return;
    if (links) this.found.set(links.filter(l => l.url));
    // Without a server to link to the list is empty, and there is nothing to wait for.
    if (links?.every(l => l.url)) return;
    if (attempt < LINK_RETRY_DELAYS.length) {
      this.timer = setTimeout(() => void this.lookup(key, fetch, attempt + 1), LINK_RETRY_DELAYS[attempt]);
    }
  }
}
