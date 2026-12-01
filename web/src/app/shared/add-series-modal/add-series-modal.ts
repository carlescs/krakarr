import { Component, OnInit, computed, inject, input, output, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { Api, errorMessage } from '../../core/api';
import { Libraries } from '../../core/libraries';
import { Library, MediaRequest, MonitorMode, QualityProfile, RootFolder, Series, SeriesLookup } from '../../core/models';
import { Toasts } from '../../core/toast';
import { Modal } from '../modal/modal';

/** Library / root folder / monitoring / profile options for adding a show, directly or by approving a request. */
@Component({
  selector: 'kr-add-series-modal',
  imports: [FormsModule, RouterLink, Modal],
  templateUrl: './add-series-modal.html',
  styleUrl: './add-series-modal.scss',
})
export class AddSeriesModal implements OnInit {
  private readonly api = inject(Api);
  private readonly toasts = inject(Toasts);
  private readonly libraryList = inject(Libraries);

  readonly show = input.required<Pick<SeriesLookup, 'tmdbId' | 'tvdbId' | 'title'>>();
  /** When set, approves this request with the chosen options instead of adding the show directly. */
  readonly request = input<MediaRequest | null>(null);
  readonly added = output<Series>();
  readonly approved = output<MediaRequest>();
  readonly closed = output<void>();

  protected readonly monitorModes: { id: MonitorMode; label: string }[] = [
    { id: 'All', label: 'All episodes' },
    { id: 'Future', label: 'Future episodes' },
    { id: 'Missing', label: 'Missing episodes' },
    { id: 'FirstSeason', label: 'First season' },
    { id: 'LatestSeason', label: 'Latest season' },
    { id: 'None', label: 'None' },
  ];
  protected readonly adding = signal(false);
  /** Series libraries (Series, Anime…); the chosen one decides the root folders and defaults offered. */
  protected readonly libraries = signal<Library[]>([]);
  protected readonly libraryId = signal(0);
  private readonly allFolders = signal<RootFolder[]>([]);
  protected readonly rootFolders = computed(() => this.allFolders().filter(f => f.libraryId === this.libraryId()));
  protected readonly profiles = signal<QualityProfile[]>([]);
  protected rootFolder = '';
  protected profileId = 0;
  protected monitor: MonitorMode = 'All';
  protected seasonFolder = true;
  protected searchNow = true;
  /** Title to add the show under; blank = the metadata title. */
  protected title = '';

  async ngOnInit() {
    this.title = this.show().title;
    const [folders, profiles] = await Promise.all([this.api.rootFolders(), this.api.qualityProfiles(), this.libraryList.load()]);
    this.allFolders.set(folders.filter(f => f.mediaType === 'Series'));
    this.profiles.set(profiles);
    this.libraries.set(this.libraryList.series());
    this.selectLibrary(this.libraryList.preferred('Series')?.id ?? folders.find(f => f.mediaType === 'Series')?.libraryId ?? 0);
  }

  /** Picks a library: its first root folder, default quality profile and default monitoring. */
  protected selectLibrary(id: number) {
    this.libraryId.set(id);
    this.rootFolder = this.rootFolders()[0]?.path ?? '';
    const library = this.libraries().find(l => l.id === id);
    this.profileId = this.profiles().find(p => p.id === library?.defaultQualityProfileId)?.id ?? this.profiles()[0]?.id ?? 0;
    this.monitor = library?.defaultMonitor ?? 'All';
  }

  /** The typed title when it differs from the metadata one, so the server only stores real edits. */
  private customTitle(): string | undefined {
    const t = this.title.trim();
    return t && t !== this.show().title ? t : undefined;
  }

  async add() {
    this.adding.set(true);
    try {
      const request = this.request();
      if (request) {
        const approved = await this.api.approveRequest(request.id, {
          qualityProfileId: this.profileId, rootFolderPath: this.rootFolder, monitor: this.monitor, seasonFolder: this.seasonFolder,
          searchNow: this.searchNow, title: this.customTitle(),
        });
        this.toasts.success(`Approved ${approved.title}`);
        this.approved.emit(approved);
        return;
      }
      const show = this.show();
      const created = await this.api.addSeries({
        tmdbId: show.tmdbId, tvdbId: show.tvdbId, qualityProfileId: this.profileId, rootFolderPath: this.rootFolder, monitor: this.monitor,
        seasonFolder: this.seasonFolder, searchForMissing: this.searchNow, title: this.customTitle(),
      });
      this.toasts.success(`Added ${created.title}`);
      this.added.emit(created);
    } catch (e) {
      this.toasts.error(errorMessage(e));
    } finally {
      this.adding.set(false);
    }
  }
}
