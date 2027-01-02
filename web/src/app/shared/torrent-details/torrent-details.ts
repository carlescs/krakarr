import { Component, OnDestroy, OnInit, computed, inject, input, output, signal } from '@angular/core';
import { DatePipe, DecimalPipe } from '@angular/common';
import { RouterLink } from '@angular/router';
import { Api, errorMessage } from '../../core/api';
import { BytesPipe, DurationPipe, SpeedPipe } from '../../core/format';
import { TorrentDetails } from '../../core/models';
import { Modal } from '../modal/modal';
import { Progress } from '../progress/progress';
import { StateBadge } from '../state-badge/state-badge';
import { TableSort } from '../../core/table-sort';
import { SortHeader } from '../sort-header/sort-header';

type Tab = 'overview' | 'files' | 'peers' | 'trackers';

/** Live details of one torrent (works for the built-in engine and external clients) or direct download. */
@Component({
  selector: 'kr-torrent-details',
  imports: [RouterLink, Modal, Progress, StateBadge, SortHeader, BytesPipe, SpeedPipe, DurationPipe, DatePipe, DecimalPipe],
  templateUrl: './torrent-details.html',
  styleUrl: './torrent-details.scss',
})
export class TorrentDetailsDialog implements OnInit, OnDestroy {
  readonly hash = input.required<string>();
  readonly name = input('');
  readonly closed = output<void>();

  private readonly api = inject(Api);
  private static readonly allTabs: { id: Tab; label: string }[] = [
    { id: 'overview', label: 'Overview' }, { id: 'files', label: 'Files' }, { id: 'peers', label: 'Peers' }, { id: 'trackers', label: 'Trackers' },
  ];
  /** A plain HTTP download: no swarm, upload or trackers to show. */
  protected readonly direct = computed(() => this.details()?.status?.client === 'direct');
  protected readonly tabs = computed(() => this.direct() ? TorrentDetailsDialog.allTabs.slice(0, 2) : TorrentDetailsDialog.allTabs);
  protected readonly tab = signal<Tab>('overview');
  protected readonly details = signal<TorrentDetails | null>(null);
  protected readonly error = signal<string | null>(null);
  // The details refresh while the dialog is open; each list keeps its chosen order across refreshes.
  protected readonly fileSort = new TableSort(computed(() => this.details()?.files ?? []), {
    name: f => f.path,
    size: { value: f => f.size, desc: true },
    progress: { value: f => f.progress, desc: true },
    priority: f => f.priority,
    availability: { value: f => f.availability, desc: true },
  });
  protected readonly peerSort = new TableSort(computed(() => this.details()?.peers ?? []), {
    address: p => p.address,
    client: p => p.client,
    flags: p => p.flags || null,
    connection: p => p.connection,
    progress: { value: p => p.progress, desc: true },
    down: { value: p => p.downloadRate, desc: true },
    up: { value: p => p.uploadRate, desc: true },
    downloaded: { value: p => p.downloaded, desc: true },
    uploaded: { value: p => p.uploaded, desc: true },
  });
  protected readonly trackerSort = new TableSort(computed(() => this.details()?.trackers ?? []), {
    tracker: t => t.url,
    tier: t => t.tier >= 0 ? t.tier : null,
    status: t => t.status,
    seeds: { value: t => t.seeds, desc: true },
    leechers: { value: t => t.leechers, desc: true },
    peers: { value: t => t.peers, desc: true },
    completed: { value: t => t.downloaded, desc: true },
    next: t => t.nextAnnounceSeconds,
  });
  protected readonly pieceChars = computed(() => (this.details()?.pieces ?? '').split(''));
  private timer?: ReturnType<typeof setInterval>;

  ngOnInit() {
    this.refresh();
    this.timer = setInterval(() => this.refresh(), 2000);
  }

  ngOnDestroy() { clearInterval(this.timer); }

  private async refresh() {
    try {
      this.details.set(await this.api.downloadDetails(this.hash()));
      this.error.set(null);
    } catch (e) {
      this.error.set(errorMessage(e));
    }
  }

  protected count(t: Tab) {
    const d = this.details();
    if (!d) return null;
    return t === 'files' || t === 'peers' || t === 'trackers' ? d[t].length : null;
  }

  protected limit(bytesPerSecond?: number) {
    return !bytesPerSecond ? '∞' : new SpeedPipe().transform(bytesPerSecond);
  }

  protected trackerStyle(status: string) {
    switch (status) {
      case 'Working': return 'bg-emerald-500/15 text-emerald-300';
      case 'Not working': return 'bg-rose-500/15 text-rose-300';
      case 'Updating': return 'bg-amber-500/15 text-amber-300';
      default: return 'bg-slate-500/15 text-slate-400';
    }
  }

  protected copy(text: string) { navigator.clipboard?.writeText(text); }
}
