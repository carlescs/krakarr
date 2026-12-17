import { Component, DestroyRef, OnInit, computed, effect, inject, signal, untracked } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { DatePipe } from '@angular/common';
import { RouterLink } from '@angular/router';
import { Api, errorMessage } from '../../core/api';
import { Events } from '../../core/events';
import { BlocklistItem, CommandInfo, HistoryEventType, HistoryItem, HistorySortKey } from '../../core/models';
import { SEARCH_DEBOUNCE_MS } from '../../core/paged-list';
import { Dialogs } from '../../core/dialogs';
import { Toasts } from '../../core/toast';
import { TableSort } from '../../core/table-sort';
import { SortHeader } from '../../shared/sort-header/sort-header';
import { Pager } from '../../shared/pager/pager';

@Component({
  selector: 'kr-activity',
  imports: [DatePipe, RouterLink, SortHeader, Pager],
  templateUrl: './activity.html',
  styleUrl: './activity.scss',
})
export class ActivityPage implements OnInit {
  private readonly api = inject(Api);
  private readonly events = inject(Events);
  private readonly destroyRef = inject(DestroyRef);
  private readonly toasts = inject(Toasts);
  private readonly dialogs = inject(Dialogs);
  protected readonly tab = signal<'history' | 'blocklist'>('history');
  protected readonly history = signal<HistoryItem[]>([]);
  protected readonly historyTotal = signal(0);
  protected readonly historyPage = signal(1);
  /** False until the first page arrives, so the empty state doesn't flash. */
  protected readonly historyLoaded = signal(false);
  protected readonly eventType = signal<HistoryEventType | ''>('');
  protected readonly eventTypes: { id: HistoryEventType | ''; label: string }[] = [
    { id: '', label: 'All events' },
    { id: 'Grabbed', label: 'Grabbed' },
    { id: 'DownloadFailed', label: 'Failed' },
    { id: 'Imported', label: 'Imported' },
    { id: 'FileDeleted', label: 'Deleted' },
    { id: 'SubtitleDownloaded', label: 'Subtitle' },
  ];
  /** The search as typed, and as sent (after the debounce). */
  protected readonly searchText = signal('');
  private readonly search = signal('');
  private readonly debounceMs = inject(SEARCH_DEBOUNCE_MS);
  private searchTimer?: ReturnType<typeof setTimeout>;
  /** Responses to older requests are dropped when a newer one was sent meanwhile. */
  private historyRequest = 0;
  protected readonly blocklist = signal<BlocklistItem[]>([]);
  protected readonly blocklistTotal = signal(0);
  protected readonly blocklistPage = signal(1);
  protected readonly busy = signal(false);
  static readonly BlocklistPageSize = 100;
  static readonly HistoryPageSize = 100;
  protected readonly blocklistPageSize = ActivityPage.BlocklistPageSize;
  protected readonly historyPageSize = ActivityPage.HistoryPageSize;
  protected readonly commands = signal<CommandInfo[]>([]);
  /** The server sorts and pages every history entry; newest first by default. */
  protected readonly historySort = TableSort.server<HistorySortKey>({
    event: {},
    release: {},
    quality: { desc: true },
    indexer: {},
    date: { desc: true },
  }, { key: 'date', desc: true });
  private readonly historyQuery = computed(() => ({ ...this.historySort.query(), eventType: this.eventType() || undefined, q: this.search() || undefined }));
  /** True when a filter hides entries, so the empty state says so. */
  protected readonly historyFiltered = computed(() => !!this.eventType() || !!this.search());

  constructor() {
    // A new sort, filter or search starts again from the first page.
    effect(() => {
      this.historyQuery();
      untracked(() => {
        this.historyPage.set(1);
        void this.loadHistory();
      });
    });
    this.destroyRef.onDestroy(() => clearTimeout(this.searchTimer));
  }

  ngOnInit() {
    this.loadCommands();
    // Failures (and so new blocklist entries) always add a history entry.
    this.events.historyAdded.pipe(takeUntilDestroyed(this.destroyRef)).subscribe(() => {
      void this.loadHistory();
      if (this.tab() === 'blocklist') this.loadBlocklist();
    });
    this.events.commandUpdated.pipe(takeUntilDestroyed(this.destroyRef)).subscribe(c =>
      this.commands.update(list => {
        const idx = list.findIndex(x => x.id === c.id);
        return idx >= 0 ? list.map(x => (x.id === c.id ? c : x)) : [c, ...list];
      }));
  }

  protected setTab(tab: 'history' | 'blocklist') {
    this.tab.set(tab);
    if (tab === 'blocklist') this.loadBlocklist();
  }

  /** Grabs and failures of library items can be blocklisted (a download still in progress is removed). */
  protected canBlocklist(h: HistoryItem) {
    return (h.eventType === 'Grabbed' || h.eventType === 'DownloadFailed') && !!(h.movieId || h.seriesId);
  }

  protected async blocklistRelease(h: HistoryItem) {
    if (!(await this.dialogs.confirm(`Blocklist ${h.sourceTitle}? It will not be grabbed again, and a download of it still in progress is removed with its files.`, { okLabel: 'Blocklist', danger: true }))) return;
    await this.run(() => this.api.blocklistHistory(h.id), 'Blocklisted');
  }

  protected async removeEntry(b: BlocklistItem) {
    await this.run(() => this.api.deleteBlocklistEntry(b.id), 'Removed from the blocklist');
    await this.loadBlocklist();
  }

  protected async clearBlocklist() {
    if (!(await this.dialogs.confirm(`Remove all ${this.blocklistTotal()} releases from the blocklist? They may be grabbed again.`, { okLabel: 'Remove', danger: true }))) return;
    await this.run(() => this.api.clearBlocklist(), 'Blocklist cleared');
    this.blocklistPage.set(1);
    await this.loadBlocklist();
  }

  protected async goToPage(page: number) {
    this.blocklistPage.set(page);
    await this.loadBlocklist();
  }

  protected async goToHistoryPage(page: number) {
    this.historyPage.set(page);
    await this.loadHistory();
  }

  protected setEventType(value: string) {
    this.eventType.set(value as HistoryEventType | '');
  }

  protected setSearch(value: string) {
    this.searchText.set(value);
    clearTimeout(this.searchTimer);
    this.searchTimer = setTimeout(() => this.search.set(value.trim()), this.debounceMs);
  }

  private async run(action: () => Promise<unknown>, success: string) {
    if (this.busy()) return;
    this.busy.set(true);
    try {
      await action();
      this.toasts.success(success);
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.busy.set(false);
    }
  }

  private async loadBlocklist() {
    const page = await this.api.blocklist(this.blocklistPage(), ActivityPage.BlocklistPageSize);
    this.blocklist.set(page.items);
    this.blocklistTotal.set(page.total);
  }

  private async loadHistory(): Promise<void> {
    const request = ++this.historyRequest;
    try {
      const page = await this.api.history({ ...this.historyQuery(), page: this.historyPage(), pageSize: ActivityPage.HistoryPageSize });
      if (request !== this.historyRequest) return;
      // Entries removed meanwhile can leave the page past the end: show the last one instead.
      const last = Math.max(1, Math.ceil(page.total / ActivityPage.HistoryPageSize));
      if (page.items.length === 0 && this.historyPage() > last) {
        this.historyPage.set(last);
        return this.loadHistory();
      }
      this.history.set(page.items);
      this.historyTotal.set(page.total);
    } catch (e) {
      if (request === this.historyRequest) this.toasts.error(errorMessage(e));
    } finally {
      if (request === this.historyRequest) this.historyLoaded.set(true);
    }
  }

  private async loadCommands() {
    this.commands.set(await this.api.commands());
  }
}
