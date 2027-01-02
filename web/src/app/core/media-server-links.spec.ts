import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { LINK_RETRY_DELAYS, MediaServerLinks } from './media-server-links';

const flush = () => vi.advanceTimersByTimeAsync(0);
const jellyfin = (url: string | null) => ({ server: 'jellyfin', displayName: 'Jellyfin', url });
const kodi = (url: string | null) => ({ server: 'kodi', displayName: 'Kodi', url });
const urls = (links: MediaServerLinks) => links.found().map(l => l.url);

describe('MediaServerLinks', () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => vi.useRealTimers());

  it('retries until every server has scanned a fresh download, showing those that have', async () => {
    const fetch = vi.fn().mockResolvedValueOnce([jellyfin(null), kodi('https://kodi/item')]).mockRejectedValueOnce(new Error('down'))
      .mockResolvedValue([jellyfin('https://jf/item'), kodi('https://kodi/item')]);
    const links = new MediaServerLinks();
    links.watch('1:10', fetch);
    await flush();
    expect(urls(links)).toEqual(['https://kodi/item']);
    await vi.advanceTimersByTimeAsync(LINK_RETRY_DELAYS[0]);
    expect(urls(links)).toEqual(['https://kodi/item']);
    await vi.advanceTimersByTimeAsync(LINK_RETRY_DELAYS[1]);
    expect(urls(links)).toEqual(['https://jf/item', 'https://kodi/item']);
    await vi.advanceTimersByTimeAsync(LINK_RETRY_DELAYS[2] * 10);
    expect(fetch).toHaveBeenCalledTimes(3);
  });

  it('gives up after the last retry', async () => {
    const fetch = vi.fn().mockResolvedValue([jellyfin(null)]);
    const links = new MediaServerLinks();
    links.watch('1:10', fetch);
    await vi.advanceTimersByTimeAsync(LINK_RETRY_DELAYS.reduce((a, b) => a + b, 0) * 2);
    expect(fetch).toHaveBeenCalledTimes(LINK_RETRY_DELAYS.length + 1);
  });

  it('asks once when no server links to titles', async () => {
    const fetch = vi.fn().mockResolvedValue([]);
    const links = new MediaServerLinks();
    links.watch('1:10', fetch);
    await vi.advanceTimersByTimeAsync(LINK_RETRY_DELAYS[0] * 10);
    expect(fetch).toHaveBeenCalledTimes(1);
  });

  it('ignores reloads of the same file and looks up again when it changes', async () => {
    const fetch = vi.fn().mockResolvedValue([jellyfin('https://jf/item')]);
    const links = new MediaServerLinks();
    links.watch('1:10', fetch);
    links.watch('1:10', fetch);
    await flush();
    expect(fetch).toHaveBeenCalledTimes(1);
    links.watch('1:11', fetch);
    await flush();
    expect(fetch).toHaveBeenCalledTimes(2);
    links.watch(null, fetch);
    expect(links.found()).toEqual([]);
  });

  it('stops retrying after a reset', async () => {
    const fetch = vi.fn().mockResolvedValue([jellyfin(null)]);
    const links = new MediaServerLinks();
    links.watch('1:10', fetch);
    await flush();
    links.reset();
    await vi.advanceTimersByTimeAsync(LINK_RETRY_DELAYS[0] * 10);
    expect(fetch).toHaveBeenCalledTimes(1);
  });
});
