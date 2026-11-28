import { Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { DatePipe } from '@angular/common';
import { RouterLink } from '@angular/router';
import { Api, errorMessage } from '../../core/api';
import { Events } from '../../core/events';
import { BlocklistItem, CommandInfo, HistoryItem } from '../../core/models';
import { Toasts } from '../../core/toast';
import { TableSort } from '../../core/table-sort';
import { SortHeader } from '../../shared/sort-header/sort-header';

@Component({
  selector: 'kr-activity',
  imports: [DatePipe, RouterLink, SortHeader],
  templateUrl: './activity.html',
  styleUrl: './activity.scss',
})
export class ActivityPage implements OnInit {
  private readonly api = inject(Api);
  private readonly events = inject(Events);
  private readonly destroyRef = inject(DestroyRef);
  private readonly toasts = inject(Toasts);
  protected readonly tab = signal<'history' | 'blocklist'>('history');
  protected readonly history = signal<HistoryItem[]>([]);
  protected readonly blocklist = signal<BlocklistItem[]>([]);
  protected readonly blocklistTotal = signal(0);
  protected readonly blocklistPage = signal(1);
  protected readonly blocklistPages = computed(() => Math.max(1, Math.ceil(this.blocklistTotal() / ActivityPage.BlocklistPageSize)));
  protected readonly busy = signal(false);
  static readonly BlocklistPageSize = 100;
  protected readonly commands = signal<CommandInfo[]>([]);
  /** The API returns history newest first. */
  protected readonly historySort = new TableSort(this.history, {
    event: h => h.eventType,
    release: h => h.sourceTitle,
    quality: h => h.quality,
    indexer: h => h.indexer,
    date: { value: h => Date.parse(h.date), desc: true },
  });

  ngOnInit() {
    this.load();
    // Failures (and so new blocklist entries) always add a history entry.
    this.events.historyAdded.pipe(takeUntilDestroyed(this.destroyRef)).subscribe(() => {
      this.load();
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
    if (!confirm(`Blocklist ${h.sourceTitle}? It will not be grabbed again, and a download of it still in progress is removed with its files.`)) return;
    await this.run(() => this.api.blocklistHistory(h.id), 'Blocklisted');
  }

  protected async removeEntry(b: BlocklistItem) {
    await this.run(() => this.api.deleteBlocklistEntry(b.id), 'Removed from the blocklist');
    await this.loadBlocklist();
  }

  protected async clearBlocklist() {
    if (!confirm(`Remove all ${this.blocklistTotal()} releases from the blocklist? They may be grabbed again.`)) return;
    await this.run(() => this.api.clearBlocklist(), 'Blocklist cleared');
    this.blocklistPage.set(1);
    await this.loadBlocklist();
  }

  protected async goToPage(page: number) {
    this.blocklistPage.set(Math.min(Math.max(page, 1), this.blocklistPages()));
    await this.loadBlocklist();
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

  private async load() {
    const [history, commands] = await Promise.all([this.api.history(undefined, 1, 100), this.api.commands()]);
    this.history.set(history.items);
    this.commands.set(commands);
  }
}
