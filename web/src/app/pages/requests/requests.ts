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
import { Dialogs } from '../../core/dialogs';
import { Toasts } from '../../core/toast';
import { AddMovieModal } from '../../shared/add-movie-modal/add-movie-modal';
import { AddSeriesModal } from '../../shared/add-series-modal/add-series-modal';
import { Modal } from '../../shared/modal/modal';
import { Poster } from '../../shared/poster/poster';

type Filter = RequestStatus | 'All';

/**
 * Requests for movies and shows (add to library, download missing titles/seasons/episodes, or switch quality profile).
 * Plain users see and withdraw their own; admins and managers see everyone's and approve or decline them.
 */
@Component({
  selector: 'kr-requests',
  imports: [DatePipe, FormsModule, RouterLink, Poster, Modal, AddMovieModal, AddSeriesModal],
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
  protected readonly pageNumber = signal(1);
  protected readonly page = signal<{ results: MediaRequest[]; totalPages: number } | null>(null);
  protected readonly items = computed(() => this.page()?.results ?? []);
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
    this.pageNumber.set(1);
    this.page.set(null);
    this.load();
  }

  protected setSort(id: string) {
    this.sortId.set(id);
    this.pageNumber.set(1);
    this.load();
  }

  protected go(page: number) {
    this.pageNumber.set(page);
    this.load();
  }

  async load() {
    const filter = this.filter(), page = this.pageNumber(), sortId = this.sortId();
    const sort = this.sorts.find(s => s.id === sortId) ?? this.sorts[0];
    try {
      const result = await this.api.requests(filter === 'All' ? undefined : filter, page,
        sort.id === 'newest' ? {} : { sort: sort.sort, desc: sort.desc });
      if (this.filter() !== filter || this.pageNumber() !== page || this.sortId() !== sortId) return;
      this.page.set(result);
      this.pageNumber.set(result.page);
      this.error.set(null);
    } catch (e) {
      this.error.set(errorMessage(e));
    }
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
