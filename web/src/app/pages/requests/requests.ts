import { Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { DatePipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { Api, errorMessage } from '../../core/api';
import { Auth } from '../../core/auth';
import { Events } from '../../core/events';
import { MediaRequest, QualityProfile, RequestSortKey, RequestStatus } from '../../core/models';
import { canDeleteRequest, requestBadge, requestDownloadScope, requestKindBadge, requestRoute } from '../../core/requests';
import { syncListUrl } from '../../core/list-url-state';
import { Dialogs } from '../../core/dialogs';
import { KrScrollEnd } from '../../core/infinite-scroll';
import { Toasts } from '../../core/toast';
import { AddMovieModal } from '../../shared/add-movie-modal/add-movie-modal';
import { AddSeriesModal } from '../../shared/add-series-modal/add-series-modal';
import { Modal } from '../../shared/modal/modal';
import { Poster } from '../../shared/poster/poster';
import { MoreMenu } from '../../shared/more-menu/more-menu';

type Filter = RequestStatus | 'All';

/**
 * Requests for movies and shows (add to library, download missing titles/seasons/episodes, or switch quality profile).
 * Plain users see and withdraw their own; admins and managers see everyone's and approve or decline them.
 */
@Component({
  selector: 'kr-requests',
  imports: [MoreMenu, DatePipe, FormsModule, RouterLink, KrScrollEnd, Poster, Modal, AddMovieModal, AddSeriesModal],
  templateUrl: './requests.html',
  styleUrl: './requests.scss',
})
export class RequestsPage implements OnInit {
  private readonly api = inject(Api);
  private readonly toasts = inject(Toasts);
  private readonly dialogs = inject(Dialogs);
  private readonly events = inject(Events);
  private readonly destroyRef = inject(DestroyRef);
  protected readonly staff = inject(Auth).isStaff;

  protected readonly filters: Filter[] = ['Pending', 'Approved', 'Declined', 'All'];
  /** Staff land on the approval queue; users on everything they asked for. */
  protected readonly filter = signal<Filter>(this.staff() ? 'Pending' : 'All');
  protected readonly sorts: { id: string; label: string; sort: RequestSortKey; desc: boolean }[] = [
    { id: 'newest', label: 'Newest first', sort: 'requested', desc: true },
    { id: 'oldest', label: 'Oldest first', sort: 'requested', desc: false },
    { id: 'title', label: 'Title', sort: 'title', desc: false },
    { id: 'year', label: 'Release year', sort: 'year', desc: true },
  ];
  /** Sorted on the server, so the order holds across pages. */
  protected readonly sortId = signal('newest');
  /** Requests of the pages loaded so far (more load as the list scrolls); null until the first page arrives. */
  protected readonly loaded = signal<MediaRequest[] | null>(null);
  protected readonly items = computed(() => this.loaded() ?? []);
  /** Pages loaded so far, and how many there are. */
  private readonly pages = signal(0);
  private readonly totalPages = signal(1);
  protected readonly loadingMore = signal(false);
  protected readonly hasMore = computed(() => this.pages() > 0 && this.pages() < this.totalPages());
  /** Bumped when the filter or sort changes; responses for an older one are dropped. */
  private generation = 0;
  protected readonly profiles = signal<QualityProfile[]>([]);
  protected readonly error = signal<string | null>(null);
  protected readonly busy = signal<number | null>(null);
  protected readonly approving = signal<MediaRequest | null>(null);
  protected readonly declining = signal<MediaRequest | null>(null);
  protected approveSearchNow = true;
  protected approveProfileId = 0;
  protected declineReason = '';

  protected readonly badgeFor = requestBadge;
  protected readonly kindBadgeFor = requestKindBadge;
  protected readonly downloadScope = requestDownloadScope;
  protected readonly route = requestRoute;
  protected canDelete(r: MediaRequest) { return canDeleteRequest(r, this.staff()); }
  protected canApprove(r: MediaRequest) {
    if (!this.staff() || r.status === 'Approved') return false;
    return !r.kind || r.kind === 'Add' || r.libraryId != null;
  }

  constructor() {
    const start = this.filter();
    let ready = false;
    syncListUrl(['status', 'sort'], params => {
      const status = params.get('status')?.toLowerCase();
      this.filter.set(this.filters.find(f => f.toLowerCase() === status) ?? start);
      this.sortId.set(this.sorts.find(s => s.id === params.get('sort'))?.id ?? 'newest');
      if (ready) this.restart(true);
      ready = true;
    }, () => ({
      status: this.filter() === start ? null : this.filter().toLowerCase(), sort: this.sortId() === 'newest' ? null : this.sortId(),
    }));
  }

  ngOnInit() {
    this.load();
    this.markSeen();
    if (this.staff()) {
      this.api.qualityProfiles().then(p => this.profiles.set(p)).catch(() => undefined);
    }
    this.events.requestsUpdated.pipe(takeUntilDestroyed(this.destroyRef)).subscribe(() => {
      this.load();
      this.markSeen();
    });
  }

  /** Approvals and declines show up right here, so they no longer need a notification. */
  private markSeen() {
    this.api.markRequestsSeen().catch(() => undefined);
  }

  protected setFilter(f: Filter) {
    this.filter.set(f);
    this.restart(true);
  }

  protected setSort(id: string) {
    this.sortId.set(id);
    this.restart(false);
  }

  /** Starts again from the first page; `clear` drops the current list meanwhile (a filter shows other requests). */
  private restart(clear: boolean) {
    this.generation++;
    this.pages.set(0);
    this.totalPages.set(1);
    this.loadingMore.set(false);
    if (clear) this.loaded.set(null);
    if (typeof window !== 'undefined' && window.scrollY > 0) window.scrollTo({ top: 0 });
    this.load();
  }

  /**
   * Reloads every page shown so far (after an approval, a decline or a live update): requests leave or join the
   * filter, so the pages shift and reloading only one would skip or repeat some.
   */
  async load() {
    const generation = this.generation;
    const count = Math.max(1, this.pages());
    try {
      const results = await Promise.all(Array.from({ length: count }, (_, i) => this.fetch(i + 1)));
      if (generation !== this.generation) return;
      const last = results.at(-1)!; // one page at least
      this.loaded.set(dedupe(results.flatMap(r => r.results)));
      this.totalPages.set(last.totalPages);
      this.pages.set(Math.min(count, last.totalPages));
      this.error.set(null);
    } catch (e) {
      if (generation === this.generation) this.error.set(errorMessage(e));
    }
  }

  /** Appends the next page when the end of the list scrolls into view. */
  protected async loadMore() {
    if (!this.hasMore() || this.loadingMore() || this.error()) return;
    const generation = this.generation;
    const page = this.pages() + 1;
    this.loadingMore.set(true);
    try {
      const result = await this.fetch(page);
      if (generation !== this.generation) return;
      this.loaded.update(list => dedupe([...(list ?? []), ...result.results]));
      this.totalPages.set(result.totalPages);
      this.pages.set(Math.min(page, result.totalPages));
    } catch (e) {
      if (generation === this.generation) this.toasts.error(errorMessage(e));
    } finally {
      if (generation === this.generation) this.loadingMore.set(false);
    }
  }

  private fetch(page: number) {
    const filter = this.filter();
    const sort = this.sorts.find(s => s.id === this.sortId()) ?? this.sorts[0];
    return this.api.requests(filter === 'All' ? undefined : filter, page, sort.id === 'newest' ? {} : { sort: sort.sort, desc: sort.desc });
  }

  protected startApprove(r: MediaRequest) {
    this.approveSearchNow = true;
    const profiles = this.profiles();
    this.approveProfileId = (r.qualityProfileId && profiles.some(p => p.id === r.qualityProfileId))
      ? r.qualityProfileId
      : (r.qualityProfileId ?? profiles[0]?.id ?? 0);
    this.approving.set(r);
  }

  async confirmApprove(r: MediaRequest) {
    this.busy.set(r.id);
    try {
      const options = r.kind === 'Quality'
        ? { qualityProfileId: this.approveProfileId || r.qualityProfileId || undefined, searchNow: this.approveSearchNow }
        : { searchNow: this.approveSearchNow };
      await this.api.approveRequest(r.id, options);
      this.toasts.success(r.kind === 'Quality' ? `Updated quality for ${r.title}` : `Approved download for ${r.title}`);
      this.approving.set(null);
      await this.load();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.busy.set(null);
    }
  }

  protected startDecline(r: MediaRequest) {
    this.declineReason = '';
    this.declining.set(r);
  }

  async decline(r: MediaRequest) {
    this.busy.set(r.id);
    try {
      await this.api.declineRequest(r.id, this.declineReason.trim());
      this.toasts.success(`Declined ${r.title}`);
      this.declining.set(null);
      await this.load();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.busy.set(null);
    }
  }

  async remove(r: MediaRequest) {
    if (!(await this.dialogs.confirm(this.staff() ? `Delete the request for ${r.title}?` : `Withdraw your request for ${r.title}?`, { okLabel: this.staff() ? 'Delete' : 'Withdraw', danger: true }))) return;
    this.busy.set(r.id);
    try {
      await this.api.deleteRequest(r.id);
      await this.load();
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.busy.set(null);
    }
  }
}

/** Pages can overlap while requests are added or handled meanwhile; keeps the first occurrence. */
function dedupe(requests: MediaRequest[]): MediaRequest[] {
  const seen = new Set<number>();
  return requests.filter(r => !seen.has(r.id) && !!seen.add(r.id));
}
