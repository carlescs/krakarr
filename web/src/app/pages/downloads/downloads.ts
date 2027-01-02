import { Component, Injector, OnDestroy, OnInit, afterNextRender, computed, effect, inject, signal, untracked } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { NgTemplateOutlet } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { Api, errorMessage } from '../../core/api';
import { Events } from '../../core/events';
import { BytesPipe, DurationPipe, SpeedPipe } from '../../core/format';
import { BulkDownloadAction, BulkResult, DownloadClientStatus, DownloadMediaInfo, ImportIssue, TorrentStatus } from '../../core/models';
import { Selection } from '../../core/selection';
import { Toasts } from '../../core/toast';
import { MediaLink, MediaLinkPicker, linkFields } from '../../shared/media-link-picker/media-link-picker';
import { Modal } from '../../shared/modal/modal';
import { Progress } from '../../shared/progress/progress';
import { StateBadge } from '../../shared/state-badge/state-badge';
import { TorrentDetailsDialog } from '../../shared/torrent-details/torrent-details';
import { ManualImportDialog } from '../../shared/manual-import/manual-import';
import { SettingsLink } from '../../shared/settings-link/settings-link';

// Heroicons outline paths (24x24), as in the sidebar.
const ICON_FILM = 'M3.375 19.5h17.25M3.375 19.5A1.125 1.125 0 0 1 2.25 18.375V5.625C2.25 5.004 2.754 4.5 3.375 4.5h17.25c.621 0 1.125.504 1.125 1.125v12.75c0 .621-.504 1.125-1.125 1.125M3.375 19.5h1.5m15.75 0h-1.5M6 4.5v15m12-15v15M2.25 9h3.75m12 0h3.75M2.25 15h3.75m12 0h3.75';
const ICON_TV = 'M6 20.25h12m-7.5-3v3m3-3v3m-10.125-3h17.25c.621 0 1.125-.504 1.125-1.125V4.875c0-.621-.504-1.125-1.125-1.125H3.375c-.621 0-1.125.504-1.125 1.125v11.25c0 .621.504 1.125 1.125 1.125Z';

const SHOW_SEEDING_KEY = 'krakarr.downloads.showSeeding';
const SORT_KEY = 'krakarr.downloads.sort';

type SortKey = 'added' | 'name' | 'eta' | 'progress' | 'size' | 'downloadRate' | 'uploadRate' | 'ratio';
interface SortOrder { key: SortKey; desc: boolean; }

/** Sort options with the direction each starts in: soonest ETA and A-Z first, otherwise the biggest/newest. */
const SORTS: readonly { key: SortKey; label: string; desc: boolean }[] = [
  { key: 'added', label: 'Added', desc: true },
  { key: 'name', label: 'Name', desc: false },
  { key: 'eta', label: 'ETA', desc: false },
  { key: 'progress', label: 'Progress', desc: true },
  { key: 'size', label: 'Size', desc: true },
  { key: 'downloadRate', label: 'Download speed', desc: true },
  { key: 'uploadRate', label: 'Upload speed', desc: true },
  { key: 'ratio', label: 'Ratio', desc: true },
];
const DEFAULT_SORT: SortOrder = { key: 'added', desc: true };

function readSort(): SortOrder {
  try {
    const stored = JSON.parse(localStorage.getItem(SORT_KEY) ?? 'null') as Partial<SortOrder> | null;
    if (stored && SORTS.some(s => s.key === stored.key)) return { key: stored.key!, desc: !!stored.desc };
  } catch { /* storage unavailable or malformed */ }
  return DEFAULT_SORT;
}

/** The value a torrent sorts by; null (no ETA: not downloading, stalled) always sorts last. */
function sortValue(d: TorrentStatus, key: SortKey): number | string | null {
  switch (key) {
    case 'added': return Date.parse(d.added) || 0;
    case 'name': return d.name;
    case 'eta': return d.state === 'Downloading' && d.etaSeconds != null ? d.etaSeconds : null;
    default: return d[key];
  }
}

/** The default category of a manual download, by what it is linked to. */
function categoryFor(link: MediaLink | null): string {
  if (!link) return 'manual';
  return link.kind === 'movie' ? 'movies' : 'tv';
}

const collator = new Intl.Collator(undefined, { numeric: true, sensitivity: 'base' });

export function sortTorrents(list: readonly TorrentStatus[], { key, desc }: SortOrder): TorrentStatus[] {
  const sign = desc ? -1 : 1;
  // Array sort is stable: ties keep the client's order (newest first).
  return [...list].sort((a, b) => {
    const x = sortValue(a, key), y = sortValue(b, key);
    if (x === y) return 0;
    if (x === null) return 1;
    if (y === null) return -1;
    return sign * (typeof x === 'string' ? collator.compare(x, y as string) : x - (y as number));
  });
}

/** Text of a download's library link: "Arrival (2016)" or "Severance · S01E01–E03". */
export function mediaLabel(info: DownloadMediaInfo): string {
  const title = info.year && !info.title.endsWith(`(${info.year})`) ? `${info.title} (${info.year})` : info.title;
  return info.episodes ? `${title} · ${info.episodes}` : title;
}

/** Lower-cased text where dots, dashes and underscores separate words as spaces do ("Alien.1979" → "alien 1979"). */
function words(text: string): string {
  return text.toLowerCase().replace(/[._-]+/g, ' ');
}

/** A torrent matches when each word of the filter appears in its name, category or linked title. */
export function matchesFilter(d: TorrentStatus, filter: string, media?: DownloadMediaInfo): boolean {
  const terms = words(filter).split(/\s+/).filter(Boolean);
  if (terms.length === 0) return true;
  const haystack = words(`${d.name} ${d.category} ${media ? mediaLabel(media) : ''}`);
  return terms.every(t => haystack.includes(t));
}

/** File name in a direct link (its last path segment), to suggest a library item from; empty when there is none. */
export function fileNameOf(url: string): string {
  try { return decodeURIComponent(new URL(url.trim()).pathname.split('/').pop() ?? ''); } catch { return ''; }
}

/** For the clients of Krakarr itself, until the server told the names of all. */
const CLIENT_LABELS: Record<string, string | undefined> = { embedded: 'Built-in', direct: 'Direct' };

const DEFAULT_CONNECTIONS = 4;

/**
 * Finished torrents go on the Seeding tab, whether they are still uploading or stopped: qBittorrent keeps completed
 * downloads seeding, and reports them as completed (pausedUP/stoppedUP) once stopped.
 */
export function isFinished(d: TorrentStatus): boolean {
  return d.state === 'Seeding' || d.state === 'Completed' || (d.state === 'Paused' && d.progress >= 100);
}

/** The list shows either finished (seeding) torrents or everything else; the default is the downloading view. */
function readShowSeeding(): boolean {
  try { return localStorage.getItem(SHOW_SEEDING_KEY) === 'true'; } catch { return false; }
}

@Component({
  selector: 'kr-downloads',
  imports: [SettingsLink, FormsModule, NgTemplateOutlet, RouterLink, Modal, MediaLinkPicker, ManualImportDialog, Progress, StateBadge, TorrentDetailsDialog, BytesPipe, SpeedPipe, DurationPipe],
  templateUrl: './downloads.html',
  styleUrl: './downloads.scss',
})
export class DownloadsPage implements OnInit, OnDestroy {
  private readonly api = inject(Api);
  private readonly toasts = inject(Toasts);
  private readonly events = inject(Events);
  private readonly injector = inject(Injector);
  private readonly query = toSignal(inject(ActivatedRoute).queryParamMap);

  /** Torrent to scroll to and highlight (`?hash=`), e.g. when coming from a movie or series page. */
  protected readonly focusHash = computed(() => this.query()?.get('hash')?.toLowerCase() ?? null);
  /** The movie/series (and episodes) of each linked download, keyed by download id. */
  protected readonly media = signal(new Map<number, DownloadMediaInfo>());
  protected readonly mediaLabel = mediaLabel;
  protected readonly icons = { film: ICON_FILM, tv: ICON_TV };

  protected readonly list = computed(() => this.events.downloads());
  protected readonly showSeeding = signal(readShowSeeding());
  protected readonly seedingCount = computed(() => this.list().filter(isFinished).length);
  /** Direct downloads don't seed, so with one on the tab it's simply "Finished". */
  protected readonly finishedLabel = computed(() => this.list().some(d => d.client === 'direct' && isFinished(d)) ? 'Finished' : 'Seeding');
  protected readonly sorts = SORTS;
  protected readonly sort = signal(readSort());
  /** Text filter on name, category and linked title; it narrows the current tab. */
  protected readonly filter = signal('');
  /** Torrents of the current tab (downloading or seeding), before the text filter. */
  private readonly tab = computed(() => {
    const seeding = this.showSeeding();
    return this.list().filter(d => isFinished(d) === seeding);
  });
  protected readonly tabCount = computed(() => this.tab().length);
  protected readonly visible = computed(() => {
    const filter = this.filter().trim();
    const media = this.media();
    const tab = this.tab();
    return sortTorrents(filter ? tab.filter(d => matchesFilter(d, filter, media.get(d.id))) : tab, this.sort());
  });
  /**
   * Multi-selection for bulk pause/resume/remove; only torrents in the current view (tab and filter) count, so
   * "Select all" picks the matching torrents and hidden ones never take part in a bulk action.
   */
  protected readonly selection = new Selection(this.visible, d => d.infoHash);
  protected readonly bulkBusy = signal(false);
  protected readonly confirmBulkRemove = signal(false);
  protected bulkDeleteData = false;
  protected readonly totalDown = computed(() => this.list().reduce((s, d) => s + d.downloadRate, 0));
  protected readonly totalUp = computed(() => this.list().reduce((s, d) => s + d.uploadRate, 0));
  protected readonly addOpen = signal(false);
  protected readonly client = signal<DownloadClientStatus | null>(null);
  /**
   * Torrents live in more than one client (e.g. some left seeding after switching): label each row with its client.
   * Direct downloads don't count (they run next to any torrent client) and always have their label.
   */
  protected readonly multiClient = computed(() =>
    (this.client()?.others ?? []).some(c => c.name !== 'direct') || new Set(this.list().map(d => d.client).filter(c => c !== 'direct')).size > 1);
  protected readonly clientErrors = computed(() => {
    const c = this.client();
    if (!c) return [];
    return [c, ...(c.others ?? [])].filter(x => x.error).map(x => ({ label: x.displayName, error: x.error! }));
  });
  protected clientLabel(name: string) {
    const c = this.client();
    return [c, ...(c?.others ?? [])].find(x => x?.name === name)?.displayName ?? CLIENT_LABELS[name] ?? name;
  }
  /** Downloads whose import failed: the dashboard's "imports need attention". */
  protected readonly importIssues = signal<ImportIssue[]>([]);
  /** The open manual import: of a download, or of a folder (`{}`). */
  protected readonly manualImport = signal<{ id?: number; name?: string } | null>(null);
  protected readonly issueBusy = signal<number | null>(null);
  private clientTimer?: ReturnType<typeof setInterval>;
  protected readonly busy = signal(false);
  protected readonly removing = signal<TorrentStatus | null>(null);
  protected readonly details = signal<TorrentStatus | null>(null);
  protected readonly magnet = signal('');
  /** What the add dialog adds: a torrent (magnet or file), or a file behind a plain link. */
  protected readonly addKind = signal<'torrent' | 'direct'>('torrent');
  protected readonly url = signal('');
  protected readonly fileName = signal('');
  protected readonly checksum = signal('');
  /** Several connections are an opt-in for each download: many servers limit or ban clients that open more than one. */
  protected readonly multiConnection = signal(false);
  protected readonly connections = signal(DEFAULT_CONNECTIONS);
  protected readonly connectionOptions = [2, 3, 4, 6, 8, 12, 16];
  protected category = 'manual';
  protected readonly file = signal<File | null>(null);
  protected readonly link = signal<MediaLink | null>(null);
  /** Torrent name to suggest a library item from: the magnet's dn= or the file name. */
  protected readonly addHint = computed(() => {
    if (this.addKind() === 'direct') return this.fileName().trim() || fileNameOf(this.url());
    const file = this.file();
    if (file) return file.name.replace(/\.torrent$/i, '');
    try { return new URLSearchParams(this.magnet().trim().replace(/^magnet:\?/i, '')).get('dn') ?? ''; } catch { return ''; }
  });
  protected deleteData = false;

  /** Ids of the linked downloads on the page; the titles are fetched again only when this set changes. */
  private readonly linkedIds = computed(() => [
    ...this.list().filter(d => d.movieId || d.seriesId).map(d => d.id),
    ...this.importIssues().filter(i => i.movieId || i.seriesId).map(i => i.id),
  ].sort((a, b) => a - b).join(','));

  constructor() {
    effect(() => {
      const ids = this.linkedIds();
      if (!ids) return;
      const known = untracked(this.media);
      if (ids.split(',').every(id => known.has(+id))) return;
      this.api.downloadMedia().then(list => this.media.set(new Map(list.map(i => [i.id, i])))).catch(() => { /* Titles for the new downloads: they show without one until the next change. */ });
    });

    // Open the tab holding the requested torrent and scroll to it, once it is in the list.
    let focused: string | null = null;
    effect(() => {
      const hash = this.focusHash();
      if (!hash || hash === focused) return;
      const target = this.list().find(d => d.infoHash.toLowerCase() === hash);
      if (!target) return;
      focused = hash;
      untracked(() => this.showSeeding.set(isFinished(target)));
      afterNextRender(() => document.getElementById('torrent-' + target.infoHash)?.scrollIntoView({ block: 'center' }), { injector: this.injector });
    });
  }

  async ngOnInit() {
    const refresh = () => {
      this.api.downloadClientStatus().then(c => this.client.set(c)).catch(() => { /* Polled: the next refresh tries again. */ });
      this.refreshIssues();
    };
    refresh();
    this.clientTimer = setInterval(refresh, 10000);
    // Prime the list before the first SignalR tick arrives.
    if (this.events.downloads().length === 0) this.events.downloads.set(await this.api.downloads());
  }

  ngOnDestroy() { clearInterval(this.clientTimer); }

  async add() {
    this.busy.set(true);
    try {
      const file = this.file();
      const magnet = this.magnet().trim();
      const link = linkFields(this.link());
      const url = this.url().trim();
      if (this.addKind() === 'direct') {
        if (!url) return;
        await this.api.addDirectDownload({
          url, connections: this.multiConnection() ? this.connections() : 1,
          fileName: this.fileName().trim() || undefined, checksum: this.checksum().trim() || undefined,
        }, this.category, link);
      } else if (file) await this.api.addTorrentFile(file, this.category, link);
      else if (magnet) await this.api.addMagnet(magnet, this.category, link);
      else return;
      this.toasts.success(this.addKind() === 'direct' ? 'Download added' : 'Torrent added');
      this.addOpen.set(false);
      this.magnet.set('');
      this.url.set('');
      this.fileName.set('');
      this.checksum.set('');
      this.multiConnection.set(false);
      this.connections.set(DEFAULT_CONNECTIONS);
      this.file.set(null);
      this.setLink(null);
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.busy.set(false);
    }
  }

  /** Linked downloads go to the movies/tv category unless the user typed their own. */
  protected setLink(link: MediaLink | null) {
    const defaults = ['manual', 'movies', 'tv', ''];
    if (defaults.includes(this.category.trim())) this.category = categoryFor(link);
    this.link.set(link);
  }

  protected segment(active: boolean) {
    return 'rounded-md px-3 py-1 font-medium transition-colors pointer-coarse:min-h-9 '
      + (active ? 'bg-surface-600 text-white shadow-sm' : 'text-slate-400 hover:text-slate-200');
  }

  protected toggleSeeding(show: boolean) {
    this.showSeeding.set(show);
    this.selection.clear();
    try { localStorage.setItem(SHOW_SEEDING_KEY, String(show)); } catch { /* storage unavailable */ }
  }

  async pause(d: TorrentStatus) { await this.api.pauseDownload(d.infoHash).catch(e => this.toasts.error(errorMessage(e))); }
  async resume(d: TorrentStatus) { await this.api.resumeDownload(d.infoHash).catch(e => this.toasts.error(errorMessage(e))); }

  /** Picking another field starts in its natural direction; the arrow button flips it. */
  protected setSort(key: SortKey) {
    this.storeSort({ key, desc: SORTS.find(s => s.key === key)?.desc ?? false });
  }

  protected flipSort() {
    this.storeSort({ ...this.sort(), desc: !this.sort().desc });
  }

  private storeSort(order: SortOrder) {
    this.sort.set(order);
    try { localStorage.setItem(SORT_KEY, JSON.stringify(order)); } catch { /* storage unavailable */ }
  }

  protected async bulk(action: BulkDownloadAction) {
    const hashes = this.selection.selected();
    if (hashes.length === 0 || this.bulkBusy()) return;
    this.bulkBusy.set(true);
    try {
      const result = await this.api.bulkDownloads(hashes, action, action === 'Remove' && this.bulkDeleteData);
      const verb = { Pause: 'Paused', Resume: 'Resumed', Remove: 'Removed' }[action];
      this.report(`${verb} ${result.affected} torrent${result.affected === 1 ? '' : 's'}`, result);
      if (action === 'Remove') {
        this.confirmBulkRemove.set(false);
        this.bulkDeleteData = false;
        this.selection.clear();
      }
      // Reflect the new states now instead of waiting for the next live update.
      this.events.downloads.set(await this.api.downloads());
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.bulkBusy.set(false);
    }
  }

  private report(message: string, result: BulkResult) {
    if (result.errors.length === 0) this.toasts.success(message);
    else this.toasts.error(`${message}; ${result.errors.length} failed: ${result.errors.slice(0, 3).join(' · ')}`);
  }

  private refreshIssues() {
    return this.api.importIssues().then(i => this.importIssues.set(i)).catch(() => { /* Polled: the next refresh tries again. */ });
  }

  /** Finished, and not waiting for the automatic import (the server refuses those). */
  protected canImportManually(d: TorrentStatus) {
    return !!d.completedAt && (d.imported || !!d.importMessage || !(d.movieId || d.seriesId));
  }

  /** Retry clears the failure so the import task tries again; dismiss stops tracking it. */
  protected async resolveIssue(issue: ImportIssue, action: 'retry' | 'dismiss') {
    if (this.issueBusy() !== null) return;
    this.issueBusy.set(issue.id);
    try {
      if (action === 'retry') await this.api.retryImport(issue.id);
      else await this.api.dismissImportIssue(issue.id);
      this.importIssues.update(list => list.filter(i => i.id !== issue.id));
      this.toasts.success(action === 'retry' ? 'Import queued again' : 'Dismissed');
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.issueBusy.set(null);
    }
  }

  /** Removes the torrent with its data and blocklists its release (the server may then search for another). */
  async removeAndBlocklist(d: TorrentStatus) {
    try {
      await this.api.blocklistDownload(d.infoHash);
      this.events.downloads.update(list => list.filter(x => x.infoHash !== d.infoHash));
      this.removing.set(null);
      this.deleteData = false;
      this.toasts.success('Removed and blocklisted');
    } catch (e) {
      this.toasts.error(errorMessage(e));
    }
  }

  async remove(d: TorrentStatus) {
    try {
      await this.api.removeDownload(d.infoHash, this.deleteData);
      this.events.downloads.update(list => list.filter(x => x.infoHash !== d.infoHash));
      this.removing.set(null);
      this.deleteData = false;
    } catch (e) {
      this.toasts.error(errorMessage(e));
    }
  }
}
