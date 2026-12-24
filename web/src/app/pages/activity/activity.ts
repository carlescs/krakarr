import { ScrollingModule } from '@angular/cdk/scrolling';
import { Component, DestroyRef, ElementRef, Injector, OnInit, computed, effect, inject, signal, untracked } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { DatePipe } from '@angular/common';
import { RouterLink } from '@angular/router';
import { Api, errorMessage } from '../../core/api';
import { Events } from '../../core/events';
import { BlocklistItem, CommandInfo, HistoryEventType, HistoryItem, HistoryQuery, HistorySortKey } from '../../core/models';
import { PagedListCache, PagedResponse, SEARCH_DEBOUNCE_MS, VirtualRowDataSource } from '../../core/paged-list';
import { syncListUrl } from '../../core/list-url-state';
import { Dialogs } from '../../core/dialogs';
import { Toasts } from '../../core/toast';
import { TableSort } from '../../core/table-sort';
import { KrVirtualTable, observeContainerWidth } from '../../core/virtual-scroll';
import { SortHeader } from '../../shared/sort-header/sort-header';
import { TabItem, Tabs } from '../../shared/tabs/tabs';

type ActivityTab = 'history' | 'blocklist' | 'tasks';

type HistoryListQuery = Omit<HistoryQuery, 'movieId' | 'seriesId' | 'page' | 'pageSize'>;

/**
 * Rows are a fixed height so the tables can be virtualized: history shows the release and its message (plus date,
 * quality and indexer on phones); the blocklist adds the title it belongs to.
 */
const HISTORY_ROW_HEIGHT = 60;
const HISTORY_MOBILE_ROW_HEIGHT = 76;
const BLOCKLIST_ROW_HEIGHT = 76;
const BLOCKLIST_MOBILE_ROW_HEIGHT = 92;
const SM_BREAKPOINT = 640;

@Component({
  selector: 'kr-activity',
  imports: [Tabs, DatePipe, RouterLink, ScrollingModule, KrVirtualTable, SortHeader],
  templateUrl: './activity.html',
  styleUrl: './activity.scss',
})
export class ActivityPage implements OnInit {
  private readonly api = inject(Api);
  private readonly events = inject(Events);
  private readonly destroyRef = inject(DestroyRef);
  private readonly toasts = inject(Toasts);
  private readonly dialogs = inject(Dialogs);
  protected readonly tab = signal<ActivityTab>('history');
  protected readonly tabs: TabItem<ActivityTab>[] = [
    { id: 'history', label: 'History' }, { id: 'blocklist', label: 'Blocklist' }, { id: 'tasks', label: 'Tasks' },
  ];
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
  protected readonly busy = signal(false);
  static readonly PageSize = 100;
  protected readonly commands = signal<CommandInfo[]>([]);
  /** The server sorts and pages every history entry; newest first by default. */
  protected readonly historySort = TableSort.server<HistorySortKey>({
    event: {},
    release: {},
    quality: { desc: true },
    indexer: {},
    date: { desc: true },
  }, { key: 'date', desc: true });
  private readonly historyQuery = computed<HistoryListQuery>(() => ({ ...this.historySort.query(), eventType: this.eventType() || undefined, q: this.search() || undefined }));
  /** True when a filter hides entries, so the empty state says so. */
  protected readonly historyFiltered = computed(() => !!this.eventType() || !!this.search());

  /** Pages of history and of the blocklist, loaded as the tables scroll and dropped again when far away (bounded). */
  private readonly historyCache = new PagedListCache<HistoryItem, HistoryListQuery>(
    untracked(() => this.historyQuery()),
    async (query, page, pageSize) => {
      const res = await this.api.history({ ...query, page, pageSize });
      return { ...res, libraryTotal: res.total };
    },
    e => this.toasts.error(errorMessage(e)),
    ActivityPage.PageSize,
  );
  private readonly blocklistCache = new PagedListCache<BlocklistItem, Record<string, never>, PagedResponse<BlocklistItem>>(
    {},
    async (_, page, pageSize) => {
      const res = await this.api.blocklist(page, pageSize);
      return { ...res, page, pageSize, libraryTotal: res.total };
    },
    e => this.toasts.error(errorMessage(e)),
    ActivityPage.PageSize,
  );
  /** True until the first page arrives, so the empty state doesn't flash. */
  protected readonly historyLoading = this.historyCache.loading;
  protected readonly historyTotal = this.historyCache.total;
  protected readonly blocklistLoading = this.blocklistCache.loading;
  protected readonly blocklistTotal = this.blocklistCache.total;

  private readonly viewportWidth = signal(typeof window !== 'undefined' ? window.innerWidth : 1024);
  private readonly mobile = computed(() => this.viewportWidth() < SM_BREAKPOINT);
  protected readonly historyRowHeight = computed(() => this.mobile() ? HISTORY_MOBILE_ROW_HEIGHT : HISTORY_ROW_HEIGHT);
  protected readonly blocklistRowHeight = computed(() => this.mobile() ? BLOCKLIST_MOBILE_ROW_HEIGHT : BLOCKLIST_ROW_HEIGHT);
  /** One virtual row per entry: its index in the list. */
  private readonly historyRows = computed(() => Array.from({ length: this.historyTotal() }, (_, i) => i));
  private readonly blocklistRows = computed(() => Array.from({ length: this.blocklistTotal() }, (_, i) => i));
  protected readonly historySource: VirtualRowDataSource<number>;
  protected readonly blocklistSource: VirtualRowDataSource<number>;
  private detachBlocklist?: () => void;

  constructor() {
    const host = inject(ElementRef<HTMLElement>);
    const injector = inject(Injector);
    this.historySource = new VirtualRowDataSource(this.historyRows, (rows, start, end) => [rows[start], rows[end]],
      (start, end) => this.historyCache.ensureRange(start, end), injector);
    this.blocklistSource = new VirtualRowDataSource(this.blocklistRows, (rows, start, end) => [rows[start], rows[end]],
      (start, end) => this.blocklistCache.ensureRange(start, end), injector);
    this.destroyRef.onDestroy(observeContainerWidth(host.nativeElement, (_, vw) => this.viewportWidth.set(vw)));
    this.destroyRef.onDestroy(() => {
      clearTimeout(this.searchTimer);
      this.historySource.destroy();
      this.blocklistSource.destroy();
      this.detachBlocklist?.();
    });

    syncListUrl(['tab', 'q', 'event', 'sort', 'desc'], params => {
      this.tab.set(this.tabs.find(t => t.id === params.get('tab'))?.id ?? 'history');
      const q = params.get('q') ?? '';
      this.searchText.set(q);
      this.search.set(q);
      this.eventType.set(this.eventTypes.find(t => t.id === params.get('event'))?.id ?? '');
      this.historySort.fromParams(params.get('sort'), params.get('desc'));
    }, () => ({
      tab: this.tab() === 'history' ? null : this.tab(), q: this.search() || null, event: this.eventType() || null, ...this.historySort.toParams(),
    }));

    // Loaded the first time the tab opens, then kept fresh while the page is open.
    effect(() => {
      if (this.tab() === 'blocklist') this.detachBlocklist ??= untracked(() => this.blocklistCache.attach());
    });

    // A new sort, filter or search starts again from the top.
    effect(() => {
      if (this.historyCache.setQuery(this.historyQuery()) && typeof window !== 'undefined' && window.scrollY > 0) window.scrollTo({ top: 0 });
    });
  }

  ngOnInit() {
    this.loadCommands();
    this.destroyRef.onDestroy(this.historyCache.attach());
    // Failures (and so new blocklist entries) always add a history entry. Only an attached (opened) list reloads.
    this.events.historyAdded.pipe(takeUntilDestroyed(this.destroyRef)).subscribe(() => {
      this.historyCache.invalidate();
      this.blocklistCache.invalidate();
    });
    this.events.commandUpdated.pipe(takeUntilDestroyed(this.destroyRef)).subscribe(c =>
      this.commands.update(list => {
        const idx = list.findIndex(x => x.id === c.id);
        return idx >= 0 ? list.map(x => (x.id === c.id ? c : x)) : [c, ...list];
      }));
  }

  protected historyAt(index: number): HistoryItem | undefined { return this.historyCache.at(index); }

  protected blocklistAt(index: number): BlocklistItem | undefined { return this.blocklistCache.at(index); }

  protected trackRow(_: number, index: number) { return index; }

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
    await this.blocklistCache.reload();
  }

  protected async clearBlocklist() {
    if (!(await this.dialogs.confirm(`Remove all ${this.blocklistTotal()} releases from the blocklist? They may be grabbed again.`, { okLabel: 'Remove', danger: true }))) return;
    await this.run(() => this.api.clearBlocklist(), 'Blocklist cleared');
    await this.blocklistCache.reload();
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

  private async loadCommands() {
    this.commands.set(await this.api.commands());
  }
}
